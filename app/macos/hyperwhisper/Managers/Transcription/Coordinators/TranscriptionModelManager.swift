//
//  TranscriptionModelManager.swift
//  hyperwhisper
//
//  TRANSCRIPTION MODEL COORDINATOR
//  This class manages model preparation, loading, and availability for transcription.
//
//  Key Features:
//  - Model preloading and exclusive loading (unloads other models)
//  - Parakeet (FluidAudio) model integration
//  - Local LLM runtime management for post-processing
//  - Model availability checking
//  - Surfaces preparation errors to the user without silent local fallbacks
//
//  Architecture Notes:
//  - Extracted from TranscriptionPipeline to separate model management concerns
//  - Coordinates between LibWhisperProvider, ParakeetProvider, and LlamaServerController
//  - Handles language-aware model selection (English-optimized vs multilingual)
//

import Combine
import Foundation
import SwiftUI

/// Manages model preparation and availability for transcription
@MainActor
class TranscriptionModelManager: ObservableObject {

    // MARK: - Dependencies

    /// Local whisper.cpp provider for model loading
    private weak var localProvider: LibWhisperProvider?

    /// Parakeet model manager for FluidAudio ASR
    private weak var parakeetModelManager: ParakeetModelManager?

    /// Parakeet provider for FluidAudio transcription
    private weak var parakeetProvider: ParakeetProvider?

    /// Qwen3 ASR model manager for FluidAudio Qwen3 models
    private weak var qwen3AsrModelManager: Qwen3AsrModelManager?

    /// Qwen3 ASR provider for FluidAudio transcription
    private var qwen3AsrProvider: (any TranscriptionProvider)?

    /// Nemotron 3.5 ASR model manager (latin + multilingual variants)
    private weak var nemotronModelManager: NemotronModelManager?

    /// Nemotron 3.5 ASR provider
    private var nemotronProvider: (any TranscriptionProvider)?

    /// Cohere Transcribe 2 model manager (Nano + 2B)
    private weak var cohereModelManager: CohereTranscribeModelManager?

    /// Cohere Transcribe 2 provider (FluidAudio)
    private var cohereProvider: (any TranscriptionProvider)?

    /// Apple Speech Analyzer provider for macOS 26+ on-device transcription
    private var speechAnalyzerProvider: (any TranscriptionProvider)?

    /// Local model manager for post-processing
    weak var localModelManager: LocalModelManager?

    /// Server controller for local post-processing runtime (llama.cpp)
    let llamaServerController = LlamaServerController()

    /// Reference to app state for error display
    private weak var appState: AppState?

    /// State update callback (updates TranscriptionPipeline.state)
    var onStateChange: ((TranscriptionState) -> Void)?

    /// One-shot recovery context for a selected Parakeet model whose weights
    /// are not installed yet. Cleared before recovery starts so repeated
    /// availability publications cannot trigger duplicate prewarms.
    private struct PendingParakeetPreparation {
        let modeId: String?
        let modelId: String
        let language: String?
        let displayName: String
        let generation: UInt
    }

    private var pendingParakeetPreparation: PendingParakeetPreparation?
    private var recoveringParakeetPreparation: (modelId: String, generation: UInt)?
    private var parakeetAvailabilityCancellable: AnyCancellable?
    private var preparationGeneration: UInt = 0

    // MARK: - Model Ready State

    enum ModelReadyState: Equatable {
        case none
        case loading(name: String)
        case ready(name: String)
        case unavailable(name: String)
        case needsNativeRelaunch
    }

    // MARK: - Published Properties

    /// Lifecycle state of the currently active transcription model
    @Published var modelReadyState: ModelReadyState = .none

    /// Available Whisper models for local transcription
    @Published var availableModels: [WhisperModel] = []

    /// Currently selected model for local transcription
    @Published var selectedModel: WhisperModel = .base

    // MARK: - Initialization

    private let parakeetIsInstalled: (ParakeetProvider, String) -> Bool

    init(parakeetIsInstalled: @escaping (ParakeetProvider, String) -> Bool = { $0.isAvailable(for: $1) }) {
        self.parakeetIsInstalled = parakeetIsInstalled
    }

    // MARK: - Dependency Injection

    /// Inject dependencies for model coordination
    /// - Parameters:
    ///   - localProvider: LibWhisperProvider for whisper.cpp models
    ///   - parakeetModelManager: Manager for Parakeet models
    ///   - parakeetProvider: Provider for Parakeet transcription
    ///   - appState: App state for error display
    func setDependencies(
        localProvider: LibWhisperProvider?,
        parakeetModelManager: ParakeetModelManager?,
        parakeetProvider: ParakeetProvider?,
        qwen3AsrModelManager: Qwen3AsrModelManager?,
        qwen3AsrProvider: (any TranscriptionProvider)?,
        nemotronModelManager: NemotronModelManager?,
        nemotronProvider: (any TranscriptionProvider)?,
        speechAnalyzerProvider: (any TranscriptionProvider)?,
        appState: AppState?,
        cohereModelManager: CohereTranscribeModelManager? = nil,
        cohereProvider: (any TranscriptionProvider)? = nil
    ) {
        let parakeetManagerChanged = self.parakeetModelManager !== parakeetModelManager
        self.localProvider = localProvider
        self.parakeetModelManager = parakeetModelManager
        self.parakeetProvider = parakeetProvider
        if let qwen3AsrModelManager { self.qwen3AsrModelManager = qwen3AsrModelManager }
        if let qwen3AsrProvider { self.qwen3AsrProvider = qwen3AsrProvider }
        self.nemotronModelManager = nemotronModelManager
        self.nemotronProvider = nemotronProvider
        self.speechAnalyzerProvider = speechAnalyzerProvider
        self.appState = appState
        if let cohereModelManager { self.cohereModelManager = cohereModelManager }
        if let cohereProvider { self.cohereProvider = cohereProvider }

        if parakeetManagerChanged {
            observeParakeetAvailability(parakeetModelManager)
        }
    }

    /// Observe model-library refreshes only to recover a currently unavailable
    /// Parakeet selection. The pending request is consumed before preparation,
    /// so unrelated refreshes and duplicate publications remain no-ops.
    private func observeParakeetAvailability(_ modelManager: ParakeetModelManager?) {
        parakeetAvailabilityCancellable = nil
        guard let modelManager else { return }

        parakeetAvailabilityCancellable = modelManager.$availableModels
            .sink { [weak self] models in
                Task { @MainActor [weak self] in
                    await self?.recoverParakeetReadinessIfNeeded(from: models)
                }
            }
    }

    /// Prepare exactly once when the unavailable Parakeet version becomes
    /// installed. A generation check prevents a late load from overwriting a
    /// newer mode's readiness state.
    private func recoverParakeetReadinessIfNeeded(from models: [ParakeetModel]) async {
        guard let pending = pendingParakeetPreparation,
              pending.generation == preparationGeneration,
              case .unavailable = modelReadyState else {
            return
        }
        if let pendingModeId = pending.modeId,
           let selectedModeId = appState?.selectedModeId,
           !selectedModeId.isEmpty,
           pendingModeId != selectedModeId {
            pendingParakeetPreparation = nil
            return
        }

        let installedModelId = pending.modelId.lowercased().contains("v2")
            ? ParakeetModelManager.Constants.v2ModelId
            : ParakeetModelManager.Constants.v3ModelId
        guard models.first(where: { $0.id == installedModelId })?.isDownloaded == true,
              let parakeetProvider else {
            return
        }

        pendingParakeetPreparation = nil
        recoveringParakeetPreparation = (
            modelId: pending.modelId,
            generation: pending.generation
        )
        modelReadyState = .loading(name: pending.displayName)
        defer {
            if recoveringParakeetPreparation?.generation == pending.generation {
                recoveringParakeetPreparation = nil
            }
        }

        do {
            try await parakeetProvider.prepareIfNeeded(
                language: pending.language,
                modelId: pending.modelId
            )
            guard pending.generation == preparationGeneration else { return }
            modelReadyState = .ready(name: pending.displayName)
            AppLogger.models.info("Parakeet \(pending.modelId, privacy: .public) became available and is ready")
        } catch is CancellationError {
            AppLogger.models.info("Parakeet readiness recovery cancelled")
        } catch TranscriptionError.modelNotDownloaded {
            guard pending.generation == preparationGeneration else { return }
            pendingParakeetPreparation = pending
            modelReadyState = .unavailable(name: pending.displayName)
            AppLogger.models.warning("Parakeet \(pending.modelId, privacy: .public) disappeared during readiness recovery")
        } catch {
            guard pending.generation == preparationGeneration else { return }
            if !showSpeechCapabilityErrorIfNeeded(error) {
                modelReadyState = .none
                onStateChange?(.error(message: "Failed to prepare \(pending.displayName)."))
            }
            let nsError = error as NSError
            AppLogger.models.error("Failed to recover Parakeet readiness; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
            // Runtime.currentManager reports the FluidAudio error identifiers
            // and load-stage diagnostics before prepareIfNeeded maps them to a
            // safe user-facing TranscriptionError. Do not send a second thin event.
        }
    }

    // MARK: - Model Preparation

    private func showSpeechCapabilityErrorIfNeeded(_ error: Error) -> Bool {
        if AppleSiliconSpeechEngine.isUnsupported(error) {
            modelReadyState = .none
        } else if case .providerNotAvailable(_, let reason)? = error as? TranscriptionError,
                  reason == SystemCapability.nativeSpeechRelaunchReason {
            modelReadyState = .needsNativeRelaunch
        } else {
            return false
        }
        onStateChange?(.error(message: error.localizedDescription))
        return true
    }

    /// Prepare a model for use (preload it immediately when mode is selected)
    /// MODEL PREPARATION FLOW:
    /// 1. Check if transcription is in progress (don't interrupt)
    /// 2. Cancel any other ongoing preparation task
    /// 3. Determine which model to load based on mode settings
    /// 4. Exclusively load the model (unload any previously loaded model)
    /// 5. Surface errors to the user without falling back to a different local model
    ///
    /// This ensures the model is ready before transcription starts, reducing latency.
    ///
    /// - Parameter mode: The transcription mode containing model information
    func prepareModel(for mode: Mode?, currentState: TranscriptionState, cancelTranscription: @escaping () -> Void) async {
        let modelId = (mode?.model ?? "").lowercased()
        if let recovery = recoveringParakeetPreparation,
           recovery.modelId == modelId,
           recovery.generation == preparationGeneration {
            return
        }

        // GUARD: Don't interrupt a transcription
        if case .transcribing = currentState {
            AppLogger.models.warning("Model preparation cancelled, transcription in progress.")
            return
        }

        preparationGeneration &+= 1
        pendingParakeetPreparation = nil
        // A mode change can start another preparation during any provider await.
        // Check before publishing either the result or a failure callback.
        let generation = preparationGeneration

        // Cancel any other ongoing task like warming
        cancelTranscription()

        // CLOUD/NO MODE CASE: No local preload — cloud failures surface as errors
        if modelId.isEmpty || modelId == "cloud" {
            modelReadyState = .ready(name: "Cloud")
            return
        }

        // SPEECH ANALYZER MODEL CASE: Prepare Apple Speech Analyzer for macOS 26+
        if isSpeechAnalyzerModel(modelId) {
            #if canImport(Speech)
            if #available(macOS 26.0, *),
               let provider = speechAnalyzerProvider as? AppleSpeechAnalyzerProvider {
                modelReadyState = .loading(name: "Apple Speech")
                do {
                    try await provider.prepareIfNeeded(language: extractLanguage(from: mode))
                    guard generation == preparationGeneration else { return }
                    modelReadyState = .ready(name: "Apple Speech")
                } catch {
                    guard generation == preparationGeneration else { return }
                    AppLogger.models.error("Failed to prepare Speech Analyzer: \(AppLogger.errorSummary(error), privacy: .public)")
                    modelReadyState = .none
                    onStateChange?(.error(message: "Failed to prepare Speech Analyzer."))
                }
            } else {
                AppLogger.models.warning("Speech Analyzer unavailable (requires macOS 26+)")
                modelReadyState = .none
                onStateChange?(.error(message: "Apple Speech Analyzer requires macOS 26 or later."))
            }
            #else
            AppLogger.models.warning("Speech Analyzer unavailable (SDK too old)")
            modelReadyState = .none
            onStateChange?(.error(message: "Apple Speech Analyzer is not available in this build."))
            #endif
            return
        }

        // PARAKEET MODEL CASE: Prepare Parakeet provider for FluidAudio (V2 or V3)
        // Both versions are handled by ParakeetProvider with version-aware loading
        if #available(macOS 13.0, *),
           isParakeetModel(modelId),
           let parakeetProvider,
           let parakeetModelManager {
            let parakeetDisplayName = Self.parakeetReadyName(for: modelId)

            AppLogger.models.info("Preparing Parakeet model for mode selection: \(modelId)")
            parakeetModelManager.refreshState()

            // A restored mode can reference weights that are not installed.
            // Check the provider's version-aware disk state before showing a
            // loading state; this avoids flashing a ready-to-load model and
            // keeps local modes from silently becoming cloud transcriptions.
            // On Intel let the provider explain the hardware requirement even
            // when the weights are absent. A download cannot help there.
            if parakeetProvider.capability.isAppleSiliconHardware,
               !parakeetIsInstalled(parakeetProvider, modelId) {
                AppLogger.models.warning("Parakeet \(modelId, privacy: .public) is not downloaded")
                pendingParakeetPreparation = PendingParakeetPreparation(
                    modeId: mode?.id?.uuidString,
                    modelId: modelId,
                    language: extractLanguage(from: mode),
                    displayName: parakeetDisplayName,
                    generation: generation
                )
                modelReadyState = .unavailable(name: parakeetDisplayName)
                return
            }

            modelReadyState = .loading(name: parakeetDisplayName)
            let language = extractLanguage(from: mode)
            do {
                // Pass specific modelId to prepare the correct version (V2 or V3)
                try await parakeetProvider.prepareIfNeeded(language: language, modelId: modelId)
                guard generation == preparationGeneration else { return }
                modelReadyState = .ready(name: parakeetDisplayName)
            } catch is CancellationError {
                AppLogger.models.info("Parakeet preparation cancelled")
            } catch TranscriptionError.modelNotDownloaded {
                guard generation == preparationGeneration else { return }
                // Missing weights are expected for a restored mode or an
                // externally-evicted cache. Keep the local-only contract:
                // preparation must neither upload audio nor start a large
                // download without consent. The status bar makes the required
                // action visible, while an actual transcription attempt
                // throws the localized `.modelNotDownloaded` error.
                AppLogger.models.warning("Parakeet \(modelId, privacy: .public) is not downloaded")
                pendingParakeetPreparation = PendingParakeetPreparation(
                    modeId: mode?.id?.uuidString,
                    modelId: modelId,
                    language: language,
                    displayName: parakeetDisplayName,
                    generation: generation
                )
                modelReadyState = .unavailable(name: parakeetDisplayName)
            } catch {
                guard generation == preparationGeneration else { return }
                let nsError = error as NSError
                AppLogger.models.error("Failed to prepare Parakeet provider; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
                if !showSpeechCapabilityErrorIfNeeded(error) {
                    modelReadyState = .none
                    onStateChange?(.error(message: "Failed to prepare \(parakeetDisplayName)."))
                }
                // Runtime.currentManager reports the FluidAudio error identifiers
                // before prepareIfNeeded maps them to TranscriptionError. Avoid
                // a duplicate event that has only the generic wrapper.
            }
            return
        }

        // QWEN3 ASR MODEL CASE: Prepare Qwen3 ASR provider for FluidAudio
        if #available(macOS 15.0, *),
           isQwen3AsrModel(modelId),
           let provider = qwen3AsrProvider as? Qwen3AsrProvider,
           let qwen3AsrModelManager {
            let displayName = Qwen3AsrModelManager.Constants.displayName
            AppLogger.models.info("Preparing Qwen3 ASR model for mode selection: \(modelId)")
            modelReadyState = .loading(name: displayName)
            qwen3AsrModelManager.refreshState()
            do {
                let lang = extractLanguage(from: mode)
                try await provider.prepareIfNeeded(language: lang, modelId: modelId)
                guard generation == preparationGeneration else { return }
                modelReadyState = .ready(name: displayName)
            } catch is CancellationError {
                AppLogger.models.info("Qwen3 ASR preparation cancelled")
            } catch TranscriptionError.modelNotDownloaded {
                guard generation == preparationGeneration else { return }
                // Missing weights are an expected state, not a load fault: show
                // the Download prompt and send no Sentry event (#1988).
                AppLogger.models.warning("Qwen3 ASR \(modelId, privacy: .public) is not downloaded")
                modelReadyState = .unavailable(name: displayName)
            } catch {
                guard generation == preparationGeneration else { return }
                AppLogger.models.error("Failed to prepare Qwen3 ASR provider: \(AppLogger.errorSummary(error), privacy: .public)")
                modelReadyState = .none
                // Both compute units failed: show the error that says what to
                // do next, not only "Failed to prepare".
                let message = Qwen3AsrRuntimeLoad.isReportedAtSource(error)
                    ? error.localizedDescription
                    : "Failed to prepare \(displayName)."
                onStateChange?(.error(message: message))
                // A failed runtime load is already in Sentry with its real
                // CoreML domain and code (Qwen3AsrRuntimeLoad.send).
                if AppLogger.isErrorLoggingEnabled,
                   !Qwen3AsrRuntimeLoad.isReportedAtSource(error) {
                    SentryService.capture(error: error, message: "Qwen3 ASR prepare failed", extras: ["modelId": modelId], tags: ["component": "models"])
                }
            }
            return
        }

        // COHERE TRANSCRIBE 2 MODEL CASE: load the Nano or the 2B through
        // FluidAudio so the first dictation does not pay the CoreML load.
        if CohereTranscribeModels.isCohereModel(modelId),
           let provider = cohereProvider as? CohereTranscribeProvider,
           let cohereModelManager {
            let displayName = Self.cohereReadyName(for: modelId)
            AppLogger.models.info("Preparing Cohere Transcribe model for mode selection: \(modelId, privacy: .public)")
            cohereModelManager.refreshState()
            guard provider.isAvailable(for: modelId) else {
                // Missing weights are an expected state: show the Download prompt (#1988).
                AppLogger.models.warning("Cohere Transcribe \(modelId, privacy: .public) is not downloaded")
                modelReadyState = .unavailable(name: displayName)
                return
            }
            modelReadyState = .loading(name: displayName)
            do {
                try await provider.prepareIfNeeded(language: extractLanguage(from: mode), modelId: modelId)
                guard generation == preparationGeneration else { return }
                modelReadyState = .ready(name: displayName)
            } catch is CancellationError {
                AppLogger.models.info("Cohere Transcribe preparation cancelled")
            } catch TranscriptionError.modelNotDownloaded {
                guard generation == preparationGeneration else { return }
                AppLogger.models.warning("Cohere Transcribe \(modelId, privacy: .public) is not downloaded")
                modelReadyState = .unavailable(name: displayName)
            } catch {
                guard generation == preparationGeneration else { return }
                let nsError = error as NSError
                AppLogger.models.error("Failed to prepare Cohere Transcribe; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
                modelReadyState = .none
                // Both compute units failed: show the error that says what to
                // do next. The runtime already sent it to Sentry.
                let message = CohereTranscribeRuntimeLoad.isReportedAtSource(error)
                    ? error.localizedDescription
                    : "Failed to prepare \(displayName)."
                onStateChange?(.error(message: message))
            }
            return
        }

        // NEMOTRON 3.5 MODEL CASE: Prepare the matching FluidAudio variant
        // (latin or multilingual). Without this branch, the first PTT after a
        // mode-switch pays the multi-second `downloadAndPreloadShared` cost
        // inside the recording's hot path.
        if #available(macOS 14.0, *),
           isNemotronModel(modelId),
           let provider = nemotronProvider as? NemotronProvider,
           let nemotronModelManager {
            let displayName = Self.nemotronReadyName(for: modelId)
            AppLogger.models.info("Preparing Nemotron model for mode selection: \(modelId)")
            modelReadyState = .loading(name: displayName)
            nemotronModelManager.refreshState()
            do {
                try await provider.prepareIfNeeded(language: extractLanguage(from: mode), modelId: modelId)
                guard generation == preparationGeneration else { return }
                modelReadyState = .ready(name: displayName)
            } catch is CancellationError {
                AppLogger.models.info("Nemotron preparation cancelled")
            } catch TranscriptionError.modelNotDownloaded {
                guard generation == preparationGeneration else { return }
                // Missing weights are an expected state, not a load fault: show
                // the Download prompt (#1988).
                AppLogger.models.warning("Nemotron \(modelId, privacy: .public) is not downloaded")
                modelReadyState = .unavailable(name: displayName)
            } catch {
                guard generation == preparationGeneration else { return }
                AppLogger.models.error("Failed to prepare Nemotron: \(AppLogger.errorSummary(error), privacy: .public)")
                // A failed load (a broken variant, #1632) must not leave the status
                // bar on Loading; the Library row offers Re-download.
                if !showSpeechCapabilityErrorIfNeeded(error) {
                    modelReadyState = .none
                }
            }
            return
        }

        // WHISPER MODEL CASE: Load specific whisper.cpp model
        guard let target = mapModelIdToWhisperModel(modelId) else {
            AppLogger.models.warning("Could not map model ID to WhisperModel: \(modelId, privacy: .public)")
            return
        }

        await loadWhisperModel(target, mode: mode, generation: generation)
    }

    /// Prepare the local LLM runtime for the active mode
    /// LOCAL RUNTIME MANAGEMENT:
    /// - Starts the bundled llama.cpp server when mode uses local post-processing
    /// - Stops the server when mode doesn't need it (saves resources)
    /// - Validates model availability before starting
    /// - Handles errors gracefully with user-friendly messages
    ///
    /// - Parameter mode: The active transcription mode
    func prepareLocalRuntime(for mode: Mode?) async {
        guard let mode else {
            // No mode selected → stop server
            llamaServerController.stop(reason: .modeChanged)
            return
        }

        let processingMode = PostProcessingMode(rawValue: mode.postProcessingMode) ?? .off
        guard processingMode == .local else {
            // Not using local post-processing → stop server
            llamaServerController.stop(reason: .providerDisabled)
            return
        }

        let providerId = mode.postProcessingProvider ?? processingMode.defaultProvider?.rawValue ?? ""
        guard let provider = PostProcessingProvider(rawValue: providerId), provider.isLocal else {
            // Not using a local provider → stop server
            llamaServerController.stop(reason: .providerDisabled)
            return
        }
        // Signal "warming up" immediately so the status bar shows feedback
        llamaServerController.markPending()

        // Try to start the llama-server with the preferred model
        do {
            // Resolve local model — let llama-server auto-detect from GGUF metadata
            guard let qwenManager = localModelManager else {
                AppLogger.transcription.info("Local LLM selected but localModelManager is nil — not yet wired")
                return  // Don't stop server; a later call will wire it
            }
            let installedModels = qwenManager.downloadedModels
            guard !installedModels.isEmpty else {
                llamaServerController.stop(reason: .modelMissing)
                AppLogger.transcription.warning("Local LLM selected but no weights are installed")
                return
            }
            let preferredId = mode.languageModel ?? ""
            let resolved = installedModels.first(where: { $0.id == preferredId }) ?? installedModels.first!
            guard let modelURL = resolved.localURL else {
                llamaServerController.stop(reason: .modelMissing)
                return
            }
            _ = try await llamaServerController.ensureRunning(
                modelId: resolved.id,
                modelURL: modelURL
            )
        } catch let serverError as LlamaServerController.Error {
            handleLocalRuntimeError(serverError)
        } catch {
            AppLogger.transcription.error("Unexpected local runtime error: \(AppLogger.errorSummary(error), privacy: .public)")
            appState?.showError("llama.runtime.genericError".localized(arguments: error.localizedDescription))
        }
    }

    /// Convenience helper that reloads the runtime for a persisted mode identifier
    /// - Parameter modeId: UUID string of the mode
    func refreshLocalRuntime(forModeId modeId: String?) async {
        guard let modeId, UUID(uuidString: modeId) != nil else {
            llamaServerController.stop(reason: .modeChanged)
            return
        }

        let mode = await PersistenceController.shared.fetchModeInBackground(withId: modeId)
        await prepareLocalRuntime(for: mode)
    }

    // MARK: - Model Management

    /// Check which models are available locally
    /// Scans the models directory and updates the availableModels list
    func checkAvailableModels() {
        availableModels = []

        // Guard against being called before provider is initialized
        guard let provider = localProvider else {
            AppLogger.models.debug("Provider not initialized, skipping model check")
            return
        }

        AppLogger.models.info("🔍 Checking available models...")

        // Check models directory for downloaded models
        // PATH CONSISTENCY: Using lowercase "hyperwhisper" to match WhisperModelManager
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!
        let modelsDirectory = appSupport.appendingPathComponent("hyperwhisper/models")

        AppLogger.models.info("📁 Checking models in: \(modelsDirectory.path)")

        for model in WhisperModel.allCases {
            let isDownloaded = provider.isModelDownloaded(model.rawValue)
            AppLogger.models.debug("   Model \(model.rawValue): \(isDownloaded ? "✅" : "❌")")
            if isDownloaded {
                availableModels.append(model)
            }
        }

        // Set selected model to first available or base
        if !availableModels.isEmpty {
            provider.setModel(availableModels.first!)
            AppLogger.models.info("🎯 Set default model to: \(self.availableModels.first!.rawValue)")
        } else {
            AppLogger.models.warning("⚠️ No models available, will use cloud fallback")
        }

        AppLogger.models.info("📦 Available models: \(self.availableModels.map { $0.rawValue }, privacy: .public)")
    }

    /// Rescan available local models (exposed for startup sync)
    func rescanAvailableLocalModels() {
        // Only scan if provider is initialized
        guard localProvider != nil else {
            AppLogger.models.debug("Skipping model scan - provider not yet initialized")
            return
        }
        checkAvailableModels()
    }

    /// Delete a downloaded model to free up space
    /// - Parameter model: The model to delete
    func deleteModel(_ model: WhisperModel) throws {
        try localProvider?.deleteModel(model)

        // Remove from available models list
        availableModels.removeAll { $0 == model }

        // If this was the selected model, pick another
        if selectedModel == model {
            selectedModel = availableModels.first ?? .base
        }
    }

    /// Get the total size of downloaded models
    /// - Returns: Total size in bytes
    func getModelsSize() -> Int64 {
        return localProvider?.getModelsSize() ?? 0
    }

    /// Preload a model and warm it up
    /// - Parameter model: The model to preload
    func preloadModel(_ model: WhisperModel) async {
        do {
            // Don't prefer English-optimized when no language is specified (auto-detect)
            try await localProvider?.preloadExclusively(model, language: nil, preferEnglishOptimized: false)
            AppLogger.models.info("Model \(model.rawValue) is preloaded and warmed")
        } catch {
            // Non-fatal: we'll still be able to load on first use
            AppLogger.models.debug("Failed to preload model \(model.rawValue): \(AppLogger.errorSummary(error), privacy: .public)")
        }
    }

    // MARK: - Ready Names

    /// The name `modelReadyState` carries while it describes `modelId` (the
    /// same id `prepareModel` reads: `Mode.model` as stored); nil for an id
    /// no branch prepares. `ModelStatusBar` compares it with the state's own
    /// name, so a mode switch whose preparation was deferred (a transcription
    /// was running) does not borrow the new mode's name, logo or badge for
    /// the model still loaded.
    static func readyName(for modelId: String) -> String? {
        let id = modelId.lowercased()
        if id.isEmpty || id == "cloud" { return "Cloud" }
        if id == "apple-speech-analyzer" { return "Apple Speech" }
        if id.hasPrefix("parakeet-tdt-") { return parakeetReadyName(for: id) }
        if id == Qwen3AsrModelManager.Constants.modelId { return Qwen3AsrModelManager.Constants.displayName }
        if CohereTranscribeModels.isCohereModel(id) { return cohereReadyName(for: id) }
        if id.hasPrefix("nemotron-asr-3.5-") { return nemotronReadyName(for: id) }
        return mapModelIdToWhisperModel(id)?.name
    }

    static func parakeetReadyName(for modelId: String) -> String {
        modelId.lowercased().contains("v2") ? "Parakeet V2" : "Parakeet V3"
    }

    static func cohereReadyName(for modelId: String) -> String {
        "\(CohereTranscribeModels.providerName) \(CohereTranscribeModels.displayName(for: modelId) ?? modelId)"
    }

    static func nemotronReadyName(for modelId: String) -> String {
        modelId.lowercased().contains("multilingual")
            ? NemotronModelManager.Constants.multilingualDisplayName
            : NemotronModelManager.Constants.latinDisplayName
    }

    // MARK: - Private Helper Methods

    /// Check if a model ID is a Parakeet model (V2 or V3)
    /// PARAKEET MODEL DETECTION:
    /// Matches any model ID starting with "parakeet-tdt-" prefix
    /// This handles both V2 (English-only) and V3 (Multilingual) models
    private func isParakeetModel(_ modelId: String) -> Bool {
        modelId.lowercased().hasPrefix("parakeet-tdt-")
    }

    /// Check if a model ID is a Qwen3 ASR model
    private func isQwen3AsrModel(_ modelId: String) -> Bool {
        modelId.lowercased() == Qwen3AsrModelManager.Constants.modelId
    }

    /// Check if a model ID is a Nemotron 3.5 ASR model (latin or multilingual).
    private func isNemotronModel(_ modelId: String) -> Bool {
        modelId.lowercased().hasPrefix("nemotron-asr-3.5-")
    }

    /// Check if a model ID is the Apple Speech Analyzer model
    private func isSpeechAnalyzerModel(_ modelId: String) -> Bool {
        modelId == "apple-speech-analyzer"
    }

    /// Load a specific Whisper model with language preferences
    private func loadWhisperModel(_ target: WhisperModel, mode: Mode?, generation: UInt) async {
        do {
            AppLogger.models.info("Switching to offline model: \(target.rawValue, privacy: .public) (modeId=\(mode?.id?.uuidString ?? "nil", privacy: .public) · preset=\(PresetType.reportingValue(for: mode), privacy: .public))")
            modelReadyState = .loading(name: target.name)
            onStateChange?(.idle)

            let lang = extractLanguage(from: mode)
            // Only prefer English-optimized model when explicitly set to English
            let preferEnglish = lang != nil && LanguageData.isEnglish(lang!)

            try await localProvider?.preloadExclusively(target, language: lang, preferEnglishOptimized: preferEnglish)
            guard generation == preparationGeneration else { return }
            modelReadyState = .ready(name: target.name)
            onStateChange?(.idle)
            AppLogger.models.info("Model \(target.rawValue, privacy: .public) ready for transcription")
        } catch is CancellationError {
            guard generation == preparationGeneration else { return }
            AppLogger.models.info("Model switch cancelled")
            onStateChange?(.idle)
        } catch TranscriptionError.modelNotDownloaded {
            guard generation == preparationGeneration else { return }
            // A missing model file is an expected state (a restored mode, a
            // deleted cache), not a load fault: show the Download prompt the
            // Parakeet path shows, and send no Sentry event (#1985).
            AppLogger.models.warning("Whisper \(target.rawValue, privacy: .public) is not downloaded")
            modelReadyState = .unavailable(name: target.name)
        } catch {
            guard generation == preparationGeneration else { return }
            AppLogger.models.error("Failed to load model \(target.rawValue, privacy: .public): \(AppLogger.errorSummary(error), privacy: .public)")
            modelReadyState = .none
            onStateChange?(.error(message: "Failed to load \(target.rawValue)."))
            if AppLogger.isErrorLoggingEnabled {
                SentryService.capture(error: error, message: "Model switch failed", extras: ["target": target.rawValue], tags: ["component": "models"])
            }
        }
    }

    /// Extract language from mode (converts "auto" to nil).
    ///
    /// Delegates to `ModeSnapshot.effectiveLanguage(_:)` rather than restating
    /// the rule: `ASRPreparationKey` is a cache key over exactly this value, and
    /// two copies of the rule can drift apart (#318).
    private func extractLanguage(from mode: Mode?) -> String? {
        ModeSnapshot.effectiveLanguage(mode?.language)
    }

    /// Handle local llama-server errors with user-friendly messages.
    private func handleLocalRuntimeError(_ serverError: LlamaServerController.Error) {
        switch serverError {
        case .modelNotFound:
            llamaServerController.stop(reason: .modelMissing)
            AppLogger.transcription.warning("Local LLM post-processing selected but no weights are installed")
        case .executableNotFound:
            AppLogger.transcription.error("Local LLM runtime executable missing")
            appState?.showError("llama.runtime.missing".localized)
        case .launchFailed(let message):
            AppLogger.transcription.error("Failed to launch local LLM runtime: \(AppLogger.errorSummary(serverError), privacy: .public)")
            appState?.showError("Could not start the local LLM runtime. \(message)")
        case .healthCheckFailed:
            AppLogger.transcription.error("Local LLM runtime failed health check")
            appState?.showError("Local LLM runtime did not start correctly. Check logs for details.")
        case .unsupportedArchitecture:
            AppLogger.transcription.warning("Local LLM runtime unavailable on Intel — local post-processing disabled")
        case .needsNativeRelaunch:
            AppLogger.transcription.warning("Local LLM runtime unavailable under Rosetta — native relaunch required")
            appState?.showError(serverError.localizedDescription)
        }
    }
}
