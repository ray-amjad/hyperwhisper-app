//
//  PostProcessingModels.swift
//  hyperwhisper
//
//  Post-Processing Models Configuration
//  Defines available language models for each post-processing provider
//

import Foundation

/// Post-Processing Model structure
struct PostProcessingModel {
    /// The model identifier used by the API
    let id: String
    
    /// The user-friendly display name shown in the UI
    let displayName: String
    
    /// Whether this model is available for general use
    let isAvailable: Bool
    
    /// Model description for tooltips
    let description: String
    
    /// Which provider this model belongs to
    let provider: PostProcessingProvider
}

/// Central registry of all available post-processing models
struct PostProcessingModels {
    
    /// All available post-processing models grouped by provider, in picker order.
    ///
    /// The rows are the shared core's (`hw_catalog::pp_model_list`, read from
    /// `shared-conformance/pp-model-list.json`); Windows and shared-dotnet build
    /// their pickers from the same function. macOS alone lists HyperWhisper Cloud
    /// as a row. A description is either plain text or a `Localizable.strings` key.
    /// To add or retire a model, edit that JSON file, not this one.
    static let availableModels: [PostProcessingModel] = ppModelRows(platform: .macos).compactMap { row in
        guard let provider = PostProcessingProvider(rawValue: row.provider) else { return nil }
        return PostProcessingModel(
            id: row.id,
            displayName: row.displayName,
            isAvailable: true,
            description: row.descriptionIsLocalizationKey ? row.description.localized : row.description,
            provider: provider
        )
    }
    
    /// Resolves a model ID, replacing deprecated IDs with their current replacements
    /// - Parameters:
    ///   - id: The model ID (possibly deprecated)
    ///   - provider: The provider the model belongs to
    /// - Returns: The resolved model ID (replacement if deprecated, original otherwise)
    ///
    /// The retired-id table is the shared core's (`hw_catalog::model_redirect`, read
    /// from `shared-conformance/pp-model-redirect-vectors.json`); Windows and
    /// shared-dotnet ask the same function. A redirect only applies when its target
    /// is a live picker row of `provider`.
    static func resolvedModelId(_ id: String, provider: PostProcessingProvider) -> String {
        let replacement = ppMigrateModelId(platform: .macos, provider: provider.rawValue, modelId: id)
        if replacement != id, model(withId: replacement, provider: provider) != nil {
            return replacement
        }
        return id
    }

    /// Get models for a specific provider
    /// - Parameter provider: The post-processing provider to filter by
    /// - Returns: Array of models for that provider
    static func models(for provider: PostProcessingProvider) -> [PostProcessingModel] {
        availableModels.filter { $0.provider == provider && $0.isAvailable }
    }
    
    /// Get a model by its ID and provider
    /// - Parameters:
    ///   - id: The model ID to look up
    ///   - provider: The provider the model belongs to
    /// - Returns: The PostProcessingModel if found, nil otherwise
    static func model(withId id: String, provider: PostProcessingProvider) -> PostProcessingModel? {
        availableModels.first { $0.id == id && $0.provider == provider }
    }
    
    /// Get the display name for a model ID
    /// - Parameters:
    ///   - id: The model ID to look up
    ///   - provider: The provider the model belongs to
    /// - Returns: The display name if found, or the ID itself as fallback
    static func displayName(for id: String, provider: PostProcessingProvider) -> String {
        // Try to find the model directly
        if let model = model(withId: id, provider: provider) {
            return model.displayName
        }

        let resolvedId = resolvedModelId(id, provider: provider)
        if resolvedId != id,
           let model = model(withId: resolvedId, provider: provider) {
            return model.displayName
        }

        // Fallback to raw ID if not found
        return id
    }
    
    /// Get default model for a provider
    /// - Parameter provider: The post-processing provider
    /// - Returns: The default model for that provider
    static func defaultModel(for provider: PostProcessingProvider) -> PostProcessingModel? {
        models(for: provider).first { $0.id == provider.defaultModel } ?? models(for: provider).first
    }
}
