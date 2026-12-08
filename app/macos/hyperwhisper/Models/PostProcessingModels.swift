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
    
    /// All available post-processing models grouped by provider
    static let availableModels: [PostProcessingModel] = [
        // MARK: - HyperWhisper Cloud Model (built-in)
        PostProcessingModel(
            id: "hyperwhisper-cloud",
            displayName: "HyperWhisper Cloud",
            isAvailable: true,
            description: "models.postProcessing.hyperwhisper.description".localized,
            provider: .hyperwhisper
        ),

        // MARK: - OpenAI Models (GPT-5.6 Luna is default)
        PostProcessingModel(
            id: "gpt-5.6-luna",
            displayName: "GPT-5.6 Luna",
            isAvailable: true,
            description: "Latest generation, fastest",
            provider: .openai
        ),
        PostProcessingModel(
            id: "gpt-6-luna",
            displayName: "GPT-6 Luna",
            isAvailable: true,
            description: "Newest generation, fast",
            provider: .openai
        ),
        // gpt-4.1 / gpt-4.1-mini rows removed (#1907): OpenAI removes both 2027-01-14 (notice
        // 2026-10-14), and the shared redirect table redirects them to gpt-6-luna, OpenAI's named replacement.
        // gpt-5 / gpt-5-mini / gpt-5-nano rows removed (#1018): OpenAI removes them
        // 2026-12-11, and the shared redirect table redirects all 3 to gpt-5.6-luna.
        // gpt-5.1 / gpt-5.4-nano rows removed (#1209): OpenAI removes them 2027-04-01.
        PostProcessingModel(
            id: "gpt-5.2",
            displayName: "GPT-5.2",
            isAvailable: true,
            description: "models.postProcessing.gpt5.2.description".localized,
            provider: .openai
        ),
        PostProcessingModel(
            id: "gpt-5.4-mini",
            displayName: "GPT-5.4 Mini",
            isAvailable: true,
            description: "Latest generation, balanced",
            provider: .openai
        ),
        PostProcessingModel(
            id: "gpt-5.4",
            displayName: "GPT-5.4",
            isAvailable: true,
            description: "Latest generation, highest quality",
            provider: .openai
        ),
        // MARK: - Anthropic Models
        // claude-haiku-4-5 / claude-sonnet-4-5 rows removed (2026-10):
        // the shared redirect table redirects both to their 5.5 successors.
        PostProcessingModel(
            id: "claude-haiku-5-5",
            displayName: "Claude Haiku 5.5",
            isAvailable: true,
            description: "Fast, cost-efficient Haiku model",
            provider: .anthropic
        ),
        PostProcessingModel(
            id: "claude-sonnet-5-5",
            displayName: "Claude Sonnet 5.5",
            isAvailable: true,
            description: "Latest Sonnet model, highest quality",
            provider: .anthropic
        ),
        PostProcessingModel(
            id: "claude-sonnet-4-6",
            displayName: "Claude 4.6 Sonnet",
            isAvailable: true,
            description: "High quality, capable Sonnet model",
            provider: .anthropic
        ),
        PostProcessingModel(
            id: "claude-sonnet-5",
            displayName: "Claude Sonnet 5",
            isAvailable: true,
            description: "Latest, most capable Sonnet model",
            provider: .anthropic
        ),

        // MARK: - Google Gemini Models
        // gemini-3.5-flash / gemini-3.7-flash rows removed: Google deprecated both
        // 2026-10-08 and routes them to 3.6 / 3.8 Flash; the shared redirect table does too.
        // gemini-2.5-flash / gemini-2.5-pro rows removed: Google deprecated both 2026-11-02
        // and routes them to 3.5 Flash Lite / 3.8 Flash from 2026-12-01; the shared redirect table does too.
        PostProcessingModel(
            id: "gemini-2.5-flash-lite",
            displayName: "Gemini 2.5 Flash Lite",
            isAvailable: true,
            description: "models.postProcessing.gemini2.5.flashLite.description".localized,
            provider: .gemini
        ),
        PostProcessingModel(
            id: "gemini-3.1-pro-preview",
            displayName: "Gemini 3.1 Pro",
            isAvailable: true,
            description: "Latest pro-level intelligence",
            provider: .gemini
        ),
        // gemini-3.1-flash-lite row removed (#798): Google shuts it down 2027-05-07,
        // and the shared redirect table redirects it to gemini-3.5-flash-lite.
        PostProcessingModel(
            id: "gemini-3.6-flash",
            displayName: "Gemini 3.6 Flash",
            isAvailable: true,
            description: "Capable flash model, frontier performance for agentic tasks",
            provider: .gemini
        ),
        PostProcessingModel(
            id: "gemini-3.8-flash",
            displayName: "Gemini 3.8 Flash",
            isAvailable: true,
            description: "Latest flash model, frontier performance for agentic tasks",
            provider: .gemini
        ),
        PostProcessingModel(
            id: "gemini-3.5-flash-lite",
            displayName: "Gemini 3.5 Flash Lite",
            isAvailable: true,
            description: "Latest lightweight flash, fast and cost-efficient",
            provider: .gemini
        ),

        // MARK: - Groq Models (ultra-fast inference)
        PostProcessingModel(
            id: "openai/gpt-oss-120b",
            displayName: "GPT OSS 120B",
            isAvailable: true,
            description: "models.postProcessing.groq.gptoss.120b.description".localized,
            provider: .groq
        ),
        PostProcessingModel(
            id: "openai/gpt-oss-20b",
            displayName: "GPT OSS 20B",
            isAvailable: true,
            description: "models.postProcessing.groq.gptoss.20b.description".localized,
            provider: .groq
        ),
        PostProcessingModel(
            id: "qwen/qwen3.8-27b",
            displayName: "Qwen 3.8 27B",
            isAvailable: true,
            description: "Latest Qwen, strong quality-to-speed ratio",
            provider: .groq
        ),

        // MARK: - xAI Grok Models
        PostProcessingModel(
            id: "grok-4.3",
            displayName: "Grok 4.3",
            isAvailable: true,
            description: "SpaceXAI's Grok 4.3 with reasoning disabled for low-latency text enhancement",
            provider: .grok
        ),
        PostProcessingModel(
            id: "grok-4.5",
            displayName: "Grok 4.5",
            isAvailable: true,
            description: "SpaceXAI's Grok 4.5 with reasoning disabled for low-latency text enhancement",
            provider: .grok
        ),
        PostProcessingModel(
            id: "grok-4.6",
            displayName: "Grok 4.6",
            isAvailable: true,
            description: "SpaceXAI's latest Grok model with a 500k context window and reasoning disabled for low-latency text enhancement",
            provider: .grok
        ),

        // MARK: - Cerebras Models (ultra-fast inference)
        PostProcessingModel(
            id: "gpt-oss-120b",
            displayName: "GPT OSS 120B",
            isAvailable: true,
            description: "models.postProcessing.cerebras.gptoss.120b.description".localized,
            provider: .cerebras
        ),
        PostProcessingModel(
            id: "qwen-3.8-27b",
            displayName: "Qwen 3.8 27B",
            isAvailable: true,
            description: "Fast, efficient general-purpose model",
            provider: .cerebras
        ),

        // MARK: - Mistral Models
        PostProcessingModel(
            id: "mistral-small-latest",
            displayName: "Mistral Small",
            isAvailable: true,
            description: "Fast, multilingual, cost-efficient",
            provider: .mistral
        ),
        PostProcessingModel(
            id: "mistral-medium-3-5",
            displayName: "Mistral Medium 3.5",
            isAvailable: true,
            description: "High quality, multilingual, balanced cost",
            provider: .mistral
        ),

        // MARK: - Local LLM Models
        PostProcessingModel(
            id: "gemma-4-E2B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E2B (Q4)",
            isAvailable: true,
            description: "models.postProcessing.gemma4.e2b.description".localized,
            provider: .localLLM
        ),
        PostProcessingModel(
            id: "gemma-4-E4B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 E4B (Q4)",
            isAvailable: true,
            description: "models.postProcessing.gemma4.e4b.description".localized,
            provider: .localLLM
        ),
        PostProcessingModel(
            id: "gemma-4-12b-it-Q4_K_M.gguf",
            displayName: "Gemma 4 12B (Q4)",
            isAvailable: true,
            description: "models.postProcessing.gemma4.12b.description".localized,
            provider: .localLLM
        ),
        PostProcessingModel(
            id: "gemma-4-26B-A4B-it-UD-Q4_K_M.gguf",
            displayName: "Gemma 4 26B MoE (Q4)",
            isAvailable: true,
            description: "models.postProcessing.gemma4.26b.moe.description".localized,
            provider: .localLLM
        ),
        PostProcessingModel(
            id: "gemma-4-31B-it-Q4_K_M.gguf",
            displayName: "Gemma 4 31B Dense (Q4)",
            isAvailable: true,
            description: "models.postProcessing.gemma4.31b.description".localized,
            provider: .localLLM
        )
    ]
    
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
