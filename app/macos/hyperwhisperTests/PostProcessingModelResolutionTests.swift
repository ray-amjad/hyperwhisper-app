//
//  PostProcessingModelResolutionTests.swift
//  hyperwhisperTests
//

import Foundation
import Testing
@testable import HyperWhisper

/// Covers the data the mode editor's `ensureValidLanguageModelSelection()` relies on
/// (`ModePostProcessingSettings.swift`) when a stored `languageModel` id is one of the
/// 5 ids retired by #217 (commit 367443a). The editor now resolves a stored id through
/// `PostProcessingModels.resolvedModelId()` before falling back to `options.first`, so
/// this asserts each retired id resolves to its documented replacement, and that the
/// replacement is actually present in that provider's picker options — the same guard
/// `ensureValidLanguageModelSelection()` checks before accepting the resolved id.
struct PostProcessingModelResolutionTests {
    @Test func retiredIdsResolveToDocumentedReplacementPresentInPickerOptions() {
        let retiredIds: [(id: String, provider: PostProcessingProvider, replacement: String)] = [
            ("moonshotai/kimi-k2-instruct", .groq, "openai/gpt-oss-120b"),
            ("open-mistral-nemo", .mistral, "mistral-small-latest"),
            // The dotted id was never Mistral's API id (#2200).
            ("mistral-medium-3.5", .mistral, "mistral-small-latest"),
            ("claude-sonnet-4-0", .anthropic, "claude-sonnet-5-5"),
            ("meta-llama/llama-4-maverick-17b-128e-instruct", .groq, "openai/gpt-oss-120b"),
            ("zai-glm-4.7", .cerebras, "gpt-oss-120b"),
            ("gpt-4.1-nano", .openai, "gpt-6-luna"),
            // OpenAI removes the gpt-5 / -mini / -nano snapshots 2026-12-11 (#1018).
            ("gpt-5-nano", .openai, "gpt-6-luna"),
            ("gpt-5-mini", .openai, "gpt-6-luna"),
            ("gpt-5", .openai, "gpt-6-luna"),
            ("gemini-3-pro-preview", .gemini, "gemini-3.8-flash"),
            ("gemini-3.1-flash-lite-preview", .gemini, "gemini-3.5-flash-lite"),
            ("gemini-2.0-flash", .gemini, "gemini-3.8-flash"),
            ("gemini-2.0-flash-lite", .gemini, "gemini-3.5-flash-lite"),
            // #798: Google shuts gemini-3.1-flash-lite down 2027-05-07.
            ("gemini-3.1-flash-lite", .gemini, "gemini-3.5-flash-lite"),
            // #1209: OpenAI removes gpt-5.1 and gpt-5.4-nano 2027-04-01.
            ("gpt-5.1", .openai, "gpt-6-luna"),
            ("gpt-5.4-nano", .openai, "gpt-6-luna"),
            // OpenAI removes gpt-4.1 2027-01-14; Google deprecated 3.5 / 3.7 Flash 2026-10-08.
            ("gpt-4.1", .openai, "gpt-6-luna"),
            ("gemini-3.5-flash", .gemini, "gemini-3.8-flash"),
            ("gemini-3.7-flash", .gemini, "gemini-3.8-flash"),
            // Google deprecated 2.5 Pro / 2.5 Flash 2026-11-02, auto-routed 2026-12-01.
            ("gemini-2.5-pro", .gemini, "gemini-3.8-flash"),
            ("gemini-2.5-flash", .gemini, "gemini-3.5-flash-lite"),
            // #1907: OpenAI removes gpt-4.1-mini 2027-01-14 too, and names gpt-6-luna.
            ("gpt-4.1-mini", .openai, "gpt-6-luna"),
            // Gemma hosted models left the Gemini API 2026-03-08 (#1019, matches Windows).
            ("gemma-3-12b-it", .gemini, "gemini-3.8-flash"),
            ("gemma-3-27b-it", .gemini, "gemini-3.8-flash"),
            ("llama3.1-8b", .cerebras, "gpt-oss-120b"),
            ("llama-3.1-8b", .cerebras, "gpt-oss-120b"),
            // Cerebras removed gemma-4-31b from the public endpoints 2026-09-03.
            ("gemma-4-31b", .cerebras, "gpt-oss-120b"),
            ("qwen-3-235b-a22b-instruct-2507", .cerebras, "gpt-oss-120b"),
            // 2026-10 catalog refresh: each old id goes straight to its final row.
            ("claude-haiku-4-5", .anthropic, "claude-haiku-5-5"),
            ("claude-haiku-4.5", .anthropic, "claude-haiku-5-5"),
            ("claude-3-5-haiku-latest", .anthropic, "claude-haiku-5-5"),
            ("claude-haiku-4-5-20251001", .anthropic, "claude-haiku-5-5"),
            ("claude-sonnet-4-5", .anthropic, "claude-sonnet-5-5"),
            ("claude-sonnet-4-5-20250929", .anthropic, "claude-sonnet-5-5"),
            ("gemini-3-flash-preview", .gemini, "gemini-3.8-flash"),
            ("qwen/qwen3.6-27b", .groq, "openai/gpt-oss-120b"),
            // Ray's 15 Dec 2026 model review: 15 text rows retired, two added.
            ("gpt-5.6-luna", .openai, "gpt-6-luna"),
            ("gpt-5.2", .openai, "gpt-6.1-terra"),
            ("gpt-5.4", .openai, "gpt-6.1-terra"),
            ("gpt-5.4-mini", .openai, "gpt-6.1-terra"),
            ("claude-sonnet-4-6", .anthropic, "claude-sonnet-5-5"),
            ("claude-sonnet-5", .anthropic, "claude-sonnet-5-5"),
            ("claude-sonnet-4-6-latest", .anthropic, "claude-sonnet-5-5"),
            ("grok-4.5", .grok, "grok-4.7"),
            ("grok-4.6", .grok, "grok-4.7"),
            ("gemini-3.6-flash", .gemini, "gemini-3.8-flash"),
            ("gemini-3.1-pro-preview", .gemini, "gemini-3.8-flash"),
            ("gemini-2.5-flash-lite", .gemini, "gemini-3.5-flash-lite"),
            ("qwen/qwen3.8-27b", .groq, "openai/gpt-oss-120b"),
            ("qwen-3.8-27b", .cerebras, "gpt-oss-120b"),
            ("mistral-medium-3-5", .mistral, "mistral-small-latest"),
        ]

        for entry in retiredIds {
            let resolved = PostProcessingModels.resolvedModelId(entry.id, provider: entry.provider)
            #expect(resolved == entry.replacement, "\(entry.id) should resolve to \(entry.replacement)")

            let options = PostProcessingModels.models(for: entry.provider)
            #expect(
                options.contains(where: { $0.id == resolved }),
                "resolved replacement \(resolved) must be a selectable option for \(entry.provider), otherwise the editor falls back to options.first instead of the intended model"
            )
        }
    }

    @Test func currentCatalogOmitsRetiredIdsAndUsesLunaAsOpenAIDefault() {
        let retired = Set([
            "gpt-4.1-nano", "gemini-3-pro-preview",
            "gemini-3.1-flash-lite-preview", "llama3.1-8b",
            "qwen-3-235b-a22b-instruct-2507",
            "gemma-4-31b",
            "claude-haiku-4-5", "claude-sonnet-4-5",
            "gemini-3-flash-preview", "qwen/qwen3.6-27b",
            "gemini-3.1-flash-lite", "gpt-5.1", "gpt-5.4-nano",
            "gpt-4.1", "gemini-3.5-flash", "gemini-3.7-flash",
            "gpt-4.1-mini",
            "gpt-5.6-luna", "gpt-5.2", "gpt-5.4", "gpt-5.4-mini",
            "claude-sonnet-4-6", "claude-sonnet-5", "grok-4.5", "grok-4.6",
            "gemini-3.6-flash", "gemini-2.5-flash-lite", "gemini-3.1-pro-preview",
            "qwen/qwen3.8-27b", "qwen-3.8-27b", "mistral-medium-3-5", "open-mistral-nemo",
        ])
        #expect(PostProcessingModels.availableModels.allSatisfy { !retired.contains($0.id) })
        #expect(PostProcessingModels.defaultModel(for: .openai)?.id == "gpt-6-luna")
        #expect(PostProcessingModels.models(for: .openai).first?.id == "gpt-6-luna")
        #expect(PostProcessingModels.model(withId: "gpt-6-luna", provider: .openai)?.displayName == "GPT-6 Luna")
        #expect(PostProcessingModels.defaultModel(for: .anthropic)?.id == "claude-haiku-5-5")
        #expect(PostProcessingModels.displayName(for: "claude-haiku-4-5", provider: .anthropic) == "Claude Haiku 5.5")
        // #1018: the gpt-5 family rows are deleted, not hidden. A stored id still
        // shows the name of the model that runs, through the redirect to GPT-6 Luna.
        for retiredId in ["gpt-5-nano", "gpt-5-mini", "gpt-5"] {
            #expect(PostProcessingModels.model(withId: retiredId, provider: .openai) == nil)
            #expect(PostProcessingModels.displayName(for: retiredId, provider: .openai) == "GPT-6 Luna")
        }
        // The two rows added by the 15 Dec 2026 review; Grok's default stays 4.3.
        #expect(PostProcessingModels.model(withId: "gpt-6.1-terra", provider: .openai)?.displayName == "GPT-6.1 Terra")
        #expect(PostProcessingModels.model(withId: "grok-4.7", provider: .grok)?.displayName == "Grok 4.7")
        #expect(PostProcessingModels.defaultModel(for: .grok)?.id == "grok-4.3")
        #expect(PostProcessingModels.displayName(for: "grok-4.6", provider: .grok) == "Grok 4.7")
        #expect(PostProcessingModels.availableModels.count == 18)
        // Removing the Cerebras row must not move the provider default, which
        // pickers resolve as `models(for:).first`.
        #expect(PostProcessingModels.defaultModel(for: .cerebras)?.id == "gpt-oss-120b")
        // #1019: Google gates the 2.5 models to past users, so a new BYOK Gemini key
        // defaults to 3.8 Flash. Google deprecated 2.5 Flash / 2.5 Pro 2026-11-02, so those
        // rows are gone (redirected); 2.5 Flash Lite, 3.6 Flash and 3.1 Pro left the
        // text picker in the 15 Dec 2026 review (they stay speech-to-text rows).
        #expect(PostProcessingProvider.gemini.defaultModel == "gemini-3.8-flash")
        #expect(PostProcessingModels.defaultModel(for: .gemini)?.id == "gemini-3.8-flash")
        #expect(PostProcessingModels.models(for: .gemini).map(\.id) == ["gemini-3.8-flash", "gemini-3.5-flash-lite"])
        #expect(!PostProcessingModels.models(for: .gemini).contains(where: { $0.id == "gemini-2.5-flash" }))
        #expect(!PostProcessingModels.models(for: .gemini).contains(where: { $0.id == "gemini-2.5-pro" }))
    }

    struct RedirectDocument: Decodable {
        let vectors: [RedirectVector]
    }

    struct RedirectVector: Decodable {
        let provider: String
        let from: String
        let to: String
        let platforms: [String]?
    }

    /// Replays `shared-conformance/pp-model-redirect-vectors.json` through THIS
    /// head's `resolvedModelId` (#1083), which asks the shared core's table
    /// (`ppMigrateModelId`). Windows (`HyperWhisper.SmokeTests`) and shared-dotnet
    /// (`HyperWhisper.CloudPostProcessing.Tests`) replay the same file through
    /// their own call sites; before the table moved into Rust, the 3 hand copies
    /// had drifted and one saved Mode ran a different model per platform.
    /// The file is repo data, not a
    /// bundled resource, so it is read from the source tree the way
    /// `DefaultModelConformanceVectorTests` reads its own.
    @Test func retiredIdsMatchTheSharedRedirectVectors() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/pp-model-redirect-vectors.json")
        let document = try JSONDecoder().decode(RedirectDocument.self, from: Data(contentsOf: url))
        #expect(document.vectors.count >= 40, "pp-model-redirect-vectors.json looks truncated")

        var checkedRows = 0
        for vector in document.vectors {
            let carried = vector.platforms?.contains("macos") ?? true
            // The shared core honours the `platforms` filter itself.
            #expect(
                ppMigrateModelId(platform: .macos, provider: vector.provider, modelId: vector.from)
                    == (carried ? vector.to : vector.from),
                "ppMigrateModelId(.macos) is wrong for \(vector.from)"
            )
            if !carried { continue }
            guard let provider = PostProcessingProvider(rawValue: vector.provider) else {
                Issue.record("\(vector.from): macOS has no provider '\(vector.provider)'")
                continue
            }
            // resolvedModelId drops a mapping whose target is not a live row, so this
            // also proves `to` is a live picker row of that provider.
            #expect(
                PostProcessingModels.resolvedModelId(vector.from, provider: provider) == vector.to,
                "\(vector.from) should resolve to \(vector.to) for \(vector.provider)"
            )
            #expect(
                PostProcessingModels.model(withId: vector.from, provider: provider) == nil,
                "retired \(vector.from) is still a \(vector.provider) picker row"
            )
            checkedRows += 1
        }
        #expect(checkedRows >= 40, "only \(checkedRows) macOS redirect rows were checked")
    }

    @Test func unknownIdIsLeftUnresolvedSoCallersFallBackToOptionsFirst() {
        // A truly unmapped id must come back unchanged — this is what tells
        // `ensureValidLanguageModelSelection()` to fall through to its
        // `options.first` last resort instead of accepting a bogus "replacement".
        let unknownId = "totally-unknown-model-id-\(UUID().uuidString)"
        let resolved = PostProcessingModels.resolvedModelId(unknownId, provider: .groq)
        #expect(resolved == unknownId)
    }

    // MARK: - shared-conformance/pp-model-list.json

    struct ModelListDocument: Decodable {
        struct Row: Decodable {
            let provider: String
            let id: String
            let displayName: String
            let description: String?
            let macosDescription: String?
            let macosDescriptionKey: String?
        }
        struct Order: Decodable {
            let macos: [String]
        }
        let rows: [Row]
        let order: Order
    }

    private static func sharedConformanceURL(_ name: String) -> URL {
        URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/\(name)")
    }

    /// Replays `shared-conformance/pp-model-list.json` through THIS head's picker
    /// API: `availableModels` must be exactly `order.macos`, in that order, with
    /// each row's display name and macOS description (a Localizable.strings key is
    /// shown localized). Windows (`HyperWhisper.SmokeTests`) and shared-dotnet
    /// (`HyperWhisper.CloudPostProcessing.Tests`) replay their own `order`.
    @Test func pickerRowsMatchTheSharedModelList() throws {
        let url = Self.sharedConformanceURL("pp-model-list.json")
        let document = try JSONDecoder().decode(ModelListDocument.self, from: Data(contentsOf: url))
        let models = PostProcessingModels.availableModels
        #expect(models.map { "\($0.provider.rawValue):\($0.id)" } == document.order.macos)
        for model in models {
            guard let row = document.rows.first(where: { $0.provider == model.provider.rawValue && $0.id == model.id }) else {
                Issue.record("\(model.id) is not a row of pp-model-list.json")
                continue
            }
            #expect(model.displayName == row.displayName, "\(model.id) display name")
            if let key = row.macosDescriptionKey {
                // A mistyped key would show the raw key in the picker.
                #expect(key.localized != key, "\(model.id): \(key) is not in Localizable.strings")
            }
            let expected = row.macosDescriptionKey.map { $0.localized } ?? row.macosDescription ?? row.description ?? ""
            #expect(model.description == expected, "\(model.id) description")
        }
        // The core's default is the provider's own default on this head.
        for provider in PostProcessingProvider.allCases {
            #expect(
                ppDefaultModelId(platform: .macos, provider: provider.rawValue) == provider.defaultModel,
                "\(provider.rawValue): the shared default differs from PostProcessingProvider.defaultModel"
            )
            #expect(PostProcessingModels.defaultModel(for: provider)?.id == provider.defaultModel)
        }
    }

    // MARK: - shared-conformance/llm-stream-vectors.json

    struct StreamLineDocument: Decodable {
        struct Vector: Decodable {
            let name: String
            let line: String
            let expect: String
            let content: String?
            let finishReason: String?
        }
        let lines: [Vector]
    }

    /// Replays `shared-conformance/llm-stream-vectors.json` through
    /// `llmParseStreamLine`, the parser `AIPostProcessor.performAIPostProcessingStreaming`
    /// runs on every line of the local LLM's SSE reply.
    @Test func streamLinesMatchTheSharedVectors() throws {
        let url = Self.sharedConformanceURL("llm-stream-vectors.json")
        let document = try JSONDecoder().decode(StreamLineDocument.self, from: Data(contentsOf: url))
        #expect(document.lines.count >= 30, "llm-stream-vectors.json looks truncated")
        for vector in document.lines {
            let got = llmParseStreamLine(line: vector.line)
            switch vector.expect {
            case "ignore":
                #expect(got == .ignore, "\(vector.name)")
            case "done":
                #expect(got == .done, "\(vector.name)")
            case "chunk":
                #expect(got == .chunk(content: vector.content, finishReason: vector.finishReason), "\(vector.name)")
            default:
                Issue.record("\(vector.name): unknown expect \(vector.expect)")
            }
        }
    }
}
