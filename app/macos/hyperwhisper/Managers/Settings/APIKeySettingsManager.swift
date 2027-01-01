//
//  APIKeySettingsManager.swift
//  hyperwhisper
//
//  API KEY SETTINGS MANAGER
//  Manages secure storage and validation of API keys for all cloud providers.
//
//  RESPONSIBILITIES:
//  - Secure API key storage using macOS Keychain
//  - API key validation for transcription and post-processing providers
//  - Migration from UserDefaults to Keychain (one-time on upgrade)
//  - Missing API key detection and reporting
//
//  SECURITY:
//  - All keys stored in Keychain (never in UserDefaults or logs)
//  - Automatic migration from old UserDefaults-based storage
//  - Observable key edits for UI binding (actual keys not logged)
//
//  SUPPORTED PROVIDERS:
//  - Transcription: HyperWhisper Cloud, OpenAI, Groq, Deepgram, AssemblyAI, ElevenLabs
//  - Post-processing: OpenAI, Anthropic, Google Gemini, Local LLM
//

import Foundation
import SwiftUI
import Combine
import os

protocol APIKeyStoring {
    func migrateFromUserDefaults() -> Bool
    func getAPIKey(for type: KeychainManager.APIKeyType) -> String
    func saveAPIKey(_ key: String, for type: KeychainManager.APIKeyType) throws
    func deleteAPIKey(for type: KeychainManager.APIKeyType) throws
}

extension KeychainManager: APIKeyStoring {}

/// Manages API keys for all cloud providers with secure Keychain storage
@MainActor
class APIKeySettingsManager: ObservableObject {

    // MARK: - Logger

    /// Logger for API key settings operations
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "APIKeySettings")

    // MARK: - API Keys

    private let keychain: APIKeyStoring
    private let isOnline: () -> Bool
    private var cachedKeys: [KeychainManager.APIKeyType: String] = [:]

    // A view can read a key while rendering. Cache even missing keys silently,
    // and publish only edits so reads never trigger a save or a view update.
    private subscript(type: KeychainManager.APIKeyType) -> String {
        get {
            if let cached = cachedKeys[type] { return cached }
            let key = keychain.getAPIKey(for: type)
            cachedKeys[type] = key
            return key
        }
        set {
            publishKey(newValue, for: type)
            saveAPIKeyToKeychain(newValue, for: type)
        }
    }

    private func publishKey(_ key: String, for type: KeychainManager.APIKeyType) {
        objectWillChange.send()
        cachedKeys[type] = key
    }

    /// OpenAI API key for cloud transcription and post-processing
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: CloudWhisperProvider, AIPostProcessor
    var openAIAPIKey: String {
        get { self[.openAI] }
        set { self[.openAI] = newValue }
    }

    /// Groq API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: CloudWhisperProvider
    var groqAPIKey: String {
        get { self[.groq] }
        set { self[.groq] = newValue }
    }

    /// Anthropic API key for post-processing
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: AIPostProcessor
    var anthropicAPIKey: String {
        get { self[.anthropic] }
        set { self[.anthropic] = newValue }
    }

    /// Google Gemini API key for post-processing
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: AIPostProcessor
    var geminiAPIKey: String {
        get { self[.gemini] }
        set { self[.gemini] = newValue }
    }

    /// Deepgram API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: DeepgramProvider
    var deepgramAPIKey: String {
        get { self[.deepgram] }
        set { self[.deepgram] = newValue }
    }

    /// AssemblyAI API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: AssemblyAIProvider
    var assemblyAIAPIKey: String {
        get { self[.assemblyAI] }
        set { self[.assemblyAI] = newValue }
    }

    /// ElevenLabs API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: ElevenLabsProvider
    var elevenLabsAPIKey: String {
        get { self[.elevenLabs] }
        set { self[.elevenLabs] = newValue }
    }

    /// Mistral API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: MistralProvider
    var mistralAPIKey: String {
        get { self[.mistral] }
        set { self[.mistral] = newValue }
    }

    /// Soniox API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: SonioxProvider
    var sonioxAPIKey: String {
        get { self[.soniox] }
        set { self[.soniox] = newValue }
    }

    /// Cerebras API key for post-processing
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: AIPostProcessor for Cerebras post-processing
    var cerebrasAPIKey: String {
        get { self[.cerebras] }
        set { self[.cerebras] = newValue }
    }

    /// Grok (xAI) API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: GrokSTTProvider
    var grokAPIKey: String {
        get { self[.grok] }
        set { self[.grok] = newValue }
    }

    /// Gemini 3.5 Transcribe API key for cloud transcription
    /// Stored securely in macOS Keychain, never in UserDefaults
    /// Used by: GeminiTranscribeProvider
    ///
    /// Deliberately NOT `geminiAPIKey`: same vendor, but a different API
    /// (`/v1beta/interactions`) and a different BYOK slot, so a key pasted for
    /// one must not silently become the other.
    var geminiTranscribeAPIKey: String {
        get { self[.geminiTranscribe] }
        set { self[.geminiTranscribe] = newValue }
    }

    /// Meta Model API key. Keychain is the only persistent store.
    var metaAPIKey: String {
        get { self[.meta] }
        set { self[.meta] = newValue }
    }

    /// Whether to use OpenAI for transcription
    /// Stored in UserDefaults (not sensitive)
    @AppStorage("useOpenAITranscription") var useOpenAITranscription: Bool = false

    // MARK: - Published Error State

    /// Validation error for API key operations
    /// Displayed in UI when keychain operations fail
    @Published var validationError: String?

    // MARK: - Initialization

    init(
        keychain: APIKeyStoring = KeychainManager.shared,
        isOnline: @escaping () -> Bool = { NetworkStatus.shared.isOnline }
    ) {
        self.keychain = keychain
        self.isOnline = isOnline
        // Legacy keys must be migrated before the first lookup.
        if keychain.migrateFromUserDefaults() {
            logger.info("✅ API keys successfully migrated to secure keychain storage")
        }
    }

    /// Called once after first draw (or windowless startup). Reuse the
    /// presence checks already made by the model library.
    func logConfigurationSummary() {
        logger.info("📋 API Key Configuration Status:")
        for type in KeychainManager.APIKeyType.allCases {
            let status = self[type].isEmpty ? "❌ Not configured" : "✅ Configured"
            logger.info("  • \(type.displayName, privacy: .public): \(status, privacy: .public)")
        }
    }

    // MARK: - Public Methods - Transcription Providers

    /// Get API key for a specific cloud transcription provider
    /// - Parameter provider: The cloud provider
    /// - Returns: The API key if set, empty string otherwise
    func apiKey(for provider: CloudProvider) -> String {
        guard let type = keychainType(for: provider) else { return "" }
        return self[type]
    }

    /// Persist and then set an API key for a specific cloud transcription provider.
    ///
    /// Keychain is the source of truth. The published in-memory value is updated only
    /// after the secure write succeeds so callers cannot mistake a transient value for
    /// a credential that will survive relaunch.
    /// - Parameters:
    ///   - key: The API key to set
    ///   - provider: The cloud provider
    /// - Returns: Whether the key was persisted successfully.
    @discardableResult
    func setAPIKey(_ key: String, for provider: CloudProvider) -> Bool {
        guard let keychainType = keychainType(for: provider) else {
            return true
        }
        guard saveAPIKeyToKeychain(key, for: keychainType) else {
            return false
        }

        publishKey(key, for: keychainType)
        return true
    }

    /// Check if a cloud provider has an API key configured
    /// - Parameter provider: The cloud provider to check
    /// - Returns: True if API key is set, false otherwise
    func hasAPIKey(for provider: CloudProvider) -> Bool {
        // Providers that don't require API keys are always considered "configured"
        guard provider.requiresAPIKey else { return true }
        return !apiKey(for: provider).isEmpty
    }

    // MARK: - Public Methods - Post-Processing Providers

    /// Get API key for a specific post-processing provider
    /// - Parameter provider: The post-processing provider
    /// - Returns: The API key if set, empty string otherwise
    func postProcessingAPIKey(for provider: PostProcessingProvider) -> String {
        switch provider {
        case .hyperwhisper:
            return ""  // HyperWhisper Cloud doesn't require an API key
        case .openai:
            return openAIAPIKey
        case .anthropic:
            return anthropicAPIKey
        case .gemini:
            return geminiAPIKey
        case .groq:
            return groqAPIKey  // Shared with transcription
        case .grok:
            return grokAPIKey  // Shared with Grok/xAI transcription
        case .cerebras:
            return cerebrasAPIKey
        case .mistral:
            return mistralAPIKey  // Shared with Mistral/Voxtral transcription
        case .localLLM:
            return ""  // Local Qwen doesn't require an API key
        }
    }

    /// Set API key for a specific post-processing provider
    /// - Parameters:
    ///   - key: The API key to set
    ///   - provider: The post-processing provider
    func setPostProcessingAPIKey(_ key: String, for provider: PostProcessingProvider) {
        switch provider {
        case .hyperwhisper:
            break  // HyperWhisper Cloud doesn't require an API key
        case .openai:
            openAIAPIKey = key
        case .anthropic:
            anthropicAPIKey = key
        case .gemini:
            geminiAPIKey = key
        case .groq:
            groqAPIKey = key  // Shared with transcription
        case .grok:
            grokAPIKey = key  // Shared with Grok/xAI transcription
        case .cerebras:
            cerebrasAPIKey = key
        case .mistral:
            mistralAPIKey = key  // Shared with Mistral/Voxtral transcription
        case .localLLM:
            break  // Local Qwen doesn't require an API key
        }
    }

    /// Check if a post-processing provider has an API key configured
    /// - Parameter provider: The post-processing provider to check
    /// - Returns: True if API key is set, false otherwise
    func hasPostProcessingAPIKey(for provider: PostProcessingProvider) -> Bool {
        guard provider.requiresAPIKey else { return true }
        return !postProcessingAPIKey(for: provider).isEmpty
    }

    // MARK: - Public Methods - Validation

    /// Get missing API keys for a given mode configuration
    /// - Parameter mode: The Mode entity to check
    /// - Returns: Array of missing API keys with their context
    func getMissingAPIKeys(for mode: Mode) -> [MissingAPIKey] {
        var missingKeys: [MissingAPIKey] = []

        // Check if we're offline first - if so and cloud is needed, return early
        let isCloudTranscription = (mode.model ?? "base").lowercased() == "cloud"
        if isCloudTranscription && !isOnline() {
            return [MissingAPIKey(context: .offline)]
        }

        // Check transcription API key if using cloud
        if isCloudTranscription {
            let cloudProviderString = CloudProvider.effectiveModeStorageValue(mode.cloudProvider)
            if let cloudProvider = CloudProvider.parse(cloudProviderString) {
                if !hasAPIKey(for: cloudProvider) {
                    missingKeys.append(MissingAPIKey(context: .transcription(cloudProvider)))
                }
            }
        }

        // Check post-processing API key if post-processing is enabled
        let postProcessingMode = mode.postProcessingMode
        if postProcessingMode != 0 { // 0 means no post-processing
            let postProviderString = mode.postProcessingProvider ?? "hyperwhisper"
            if let postProvider = PostProcessingProvider(rawValue: postProviderString) {
                if postProvider.requiresAPIKey && !hasPostProcessingAPIKey(for: postProvider) {
                    // Check if we already added this provider for transcription (deduplication)
                    let alreadyAdded = missingKeys.contains { key in
                        if case .transcription(let transcriptionProvider) = key.context {
                            return transcriptionProvider.rawValue == postProvider.rawValue
                        }
                        return false
                    }

                    if !alreadyAdded {
                        missingKeys.append(MissingAPIKey(context: .postProcessing(postProvider)))
                    }
                }
            }
        }

        return missingKeys
    }

    /// Get missing API keys for a mode snapshot (thread-safe, no Core Data dependency).
    func getMissingAPIKeys(for snapshot: ModeSnapshot) -> [MissingAPIKey] {
        var missingKeys: [MissingAPIKey] = []

        let isCloudTranscription = snapshot.model.lowercased() == "cloud"
        if isCloudTranscription && !isOnline() {
            return [MissingAPIKey(context: .offline)]
        }

        if isCloudTranscription {
            if let cloudProvider = CloudProvider.parse(snapshot.cloudProvider) {
                if !hasAPIKey(for: cloudProvider) {
                    missingKeys.append(MissingAPIKey(context: .transcription(cloudProvider)))
                }
            }
        }

        if snapshot.postProcessingMode != 0 {
            if let postProvider = PostProcessingProvider(rawValue: snapshot.postProcessingProvider) {
                if postProvider.requiresAPIKey && !hasPostProcessingAPIKey(for: postProvider) {
                    let alreadyAdded = missingKeys.contains { key in
                        if case .transcription(let transcriptionProvider) = key.context {
                            return transcriptionProvider.rawValue == postProvider.rawValue
                        }
                        return false
                    }
                    if !alreadyAdded {
                        missingKeys.append(MissingAPIKey(context: .postProcessing(postProvider)))
                    }
                }
            }
        }

        return missingKeys
    }

    /// Check if only post-processing keys are missing (non-blocking scenario)
    /// - Parameter missingKeys: Array of missing API keys
    /// - Returns: True if only post-processing keys are missing
    static func onlyPostProcessingKeysMissing(_ missingKeys: [MissingAPIKey]) -> Bool {
        guard !missingKeys.isEmpty else { return false }
        return missingKeys.allSatisfy { key in
            if case .postProcessing = key.context {
                return true
            }
            return false
        }
    }

    // MARK: - Private Methods - Keychain Management

    /// Save an API key to keychain
    /// - Parameters:
    ///   - key: The API key to save (empty string deletes the key)
    ///   - type: The type of API key
    @discardableResult
    private func saveAPIKeyToKeychain(_ key: String, for type: KeychainManager.APIKeyType) -> Bool {
        do {
            if key.isEmpty {
                // Delete the key if empty string is provided
                try keychain.deleteAPIKey(for: type)
            } else {
                // Save the new key
                try keychain.saveAPIKey(key, for: type)
            }
            validationError = nil
            return true
        } catch {
            // Log error but don't crash - API key functionality should degrade gracefully
            logger.error("❌ Failed to update \(type.displayName, privacy: .public) API key: \(AppLogger.errorSummary(error), privacy: .public)")
            validationError = "Failed to save API key: \(error.localizedDescription)"
            return false
        }
    }

    private func keychainType(for provider: CloudProvider) -> KeychainManager.APIKeyType? {
        switch provider {
        case .hyperwhisper, .microsoftAzureSpeech, .googleSpeech:
            return nil
        case .openai:
            return .openAI
        case .groq:
            return .groq
        case .deepgram:
            return .deepgram
        case .assemblyAI:
            return .assemblyAI
        case .elevenLabs:
            return .elevenLabs
        case .mistral:
            return .mistral
        case .soniox:
            return .soniox
        case .gemini:
            return .gemini
        case .grok:
            return .grok
        case .geminiTranscribe:
            return .geminiTranscribe
        case .meta:
            return .meta
        }
    }
}

// MARK: - Supporting Types

/// Structure representing a missing API key with context
struct MissingAPIKey: Equatable {
    enum Context: Equatable {
        case transcription(CloudProvider)
        case postProcessing(PostProcessingProvider)
        case offline // Special case when offline and cloud is needed
    }

    let context: Context

    /// Display name for the missing key (e.g., "Groq (transcription)")
    var displayName: String {
        switch context {
        case .transcription(let provider):
            return "\(provider.displayName) (transcription)"
        case .postProcessing(let provider):
            return "\(provider.displayName) (post-processing)"
        case .offline:
            return "Internet connection"
        }
    }

    /// Short name without context (used when deduping)
    var providerName: String {
        switch context {
        case .transcription(let provider):
            return provider.displayName
        case .postProcessing(let provider):
            return provider.displayName
        case .offline:
            return "Offline"
        }
    }
}

// MARK: - CloudProviderAPIKeyProviding Conformance

extension APIKeySettingsManager: CloudProviderAPIKeyProviding {}
