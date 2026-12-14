//
//  TranscriptionPipeline+Models.swift
//  hyperwhisper
//
//  Model mapping and lifecycle helpers.
//

import Foundation

/// Map a string model identifier to the `WhisperModel` enum.
/// Accepts legacy and variant identifiers (e.g. "ggml-small", "small.en", "large-v3-turbo").
func mapModelIdToWhisperModel(_ id: String) -> WhisperModel? {
    // Try exact match first (new model IDs from the API).
    if let exactMatch = WhisperModel(rawValue: id) {
        return exactMatch
    }

    // Be flexible: support identifiers like "ggml-small", "small.en", "medium-v3", etc.
    let lower = id.lowercased()

    // Check for English variants first (more specific).
    if lower.contains("tiny") && lower.contains(".en") { return .tinyEn }
    if lower.contains("base") && lower.contains(".en") { return .baseEn }
    if lower.contains("small") && lower.contains(".en") { return .smallEn }
    if lower.contains("medium") && lower.contains(".en") { return .mediumEn }

    // Check for large model variants.
    if lower.contains("large-v3_turbo") || lower.contains("large-v3-turbo") { return .largeV3Turbo }
    if lower.contains("large-v3") { return .largeV3 }
    if lower.contains("large-v2") || lower.contains("large_v2") { return .largeV2 }

    // Check for base multilingual models.
    if lower.contains("tiny") { return .tiny }
    if lower.contains("base") { return .base }
    if lower.contains("small") { return .small }
    if lower.contains("medium") { return .medium }

    // Fallback for any other large references (default to latest).
    if lower.contains("large") { return .largeV3 }

    return nil
}

extension TranscriptionPipeline {

    /// Prepare a model for use (preload it immediately when mode is selected).
    /// This ensures the model is ready before transcription starts.
    @MainActor
    func prepareModel(for mode: Mode?) async {
        await modelCoordinator.prepareModel(
            for: mode,
            currentState: state,
            cancelTranscription: { [weak self] in
                self?.cancelTranscription()
            }
        )
    }

    /// Prepare the local LLM runtime for the active mode.
    @MainActor
    func prepareLocalRuntime(for mode: Mode?) async {
        await modelCoordinator.prepareLocalRuntime(for: mode)
    }

    /// Reload the runtime for a persisted mode identifier.
    @MainActor
    func refreshLocalRuntime(forModeId modeId: String?) async {
        await modelCoordinator.refreshLocalRuntime(forModeId: modeId)
    }

    /// Re-evaluate the selected Parakeet or Nemotron mode after its installed-model
    /// state changes.
    @MainActor
    func refreshParakeetReadiness(forModeId modeId: String?) async {
        guard let modeId, UUID(uuidString: modeId) != nil else {
            return
        }

        pendingParakeetReadinessModeId = modeId
        await refreshPendingParakeetReadinessIfReady()
    }

    /// Apply a queued readiness refresh only when it cannot cancel active work.
    @MainActor
    func refreshPendingParakeetReadinessIfReady() async {
        guard state_isReadyForTranscription(),
              let modeId = pendingParakeetReadinessModeId else {
            return
        }
        guard appState?.selectedModeId == modeId else {
            pendingParakeetReadinessModeId = nil
            return
        }
        guard let mode = await PersistenceController.shared.fetchModeInBackground(withId: modeId) else {
            return
        }

        // The background fetch yields. Recheck both state and request identity
        // before invoking prepareModel, which intentionally cancels stale work.
        guard state_isReadyForTranscription(),
              pendingParakeetReadinessModeId == modeId,
              appState?.selectedModeId == modeId else {
            if pendingParakeetReadinessModeId == modeId,
               appState?.selectedModeId != modeId {
                pendingParakeetReadinessModeId = nil
            }
            return
        }
        pendingParakeetReadinessModeId = nil

        guard Self.installChangeNeedsPrepare(
            modelId: mode.model ?? "",
            readyState: modelCoordinator.modelReadyState
        ) else {
            return
        }

        await prepareModel(for: mode)
    }

    /// Whether an install change (a download landing, weights removed) should
    /// prepare the selected mode's model again.
    ///
    /// Nemotron shares this path: a Re-download of a broken variant (#1632)
    /// must prepare it again, or the status bar never returns to Ready.
    /// So does Whisper: a mode whose file was missing or truncated at launch
    /// says No Model until a download lands, and only a prepare makes it
    /// Ready (#1632). So does Qwen3 ASR: a mode with no weights says Download
    /// (#1988) until the download lands (#2708). Cohere Transcribe follows
    /// Qwen3. A Whisper, Qwen3 or Cohere mode that is already Ready is left
    /// alone, so downloading some other model does not reload it.
    @MainActor
    static func installChangeNeedsPrepare(
        modelId: String,
        readyState: TranscriptionModelManager.ModelReadyState
    ) -> Bool {
        let isFluidAudioModel = ParakeetModelManager.Constants.canonicalModelId(for: modelId) != nil
            || NemotronModelManager.variant(forModelId: modelId) != nil
        if isFluidAudioModel { return true }

        let isWhisperModel = mapModelIdToWhisperModel(modelId.lowercased()) != nil
        let isQwen3AsrModel = modelId.lowercased() == Qwen3AsrModelManager.Constants.modelId
        let isCohereModel = CohereTranscribeModels.isCohereModel(modelId)
        guard isWhisperModel || isQwen3AsrModel || isCohereModel else { return false }
        if case .ready = readyState { return false }
        return true
    }

    /// Delete a downloaded model to free up space.
    func deleteModel(_ model: WhisperModel) throws {
        try modelCoordinator.deleteModel(model)

        // Sync with local properties.
        availableModels = modelCoordinator.availableModels
        selectedModel = modelCoordinator.selectedModel
    }

    /// Get the total size of downloaded models.
    func getModelsSize() -> Int64 {
        return modelCoordinator.getModelsSize()
    }

    /// Preload a model and warm it up (if desired).
    @MainActor
    func preloadModel(_ model: WhisperModel) async {
        await modelCoordinator.preloadModel(model)
    }

    /// Rescan available local models (exposed for startup sync).
    @MainActor
    func rescanAvailableLocalModels() {
        modelCoordinator.rescanAvailableLocalModels()

        // Sync with local properties.
        availableModels = modelCoordinator.availableModels
        selectedModel = modelCoordinator.selectedModel
    }
}
