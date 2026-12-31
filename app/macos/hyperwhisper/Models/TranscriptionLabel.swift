//
//  TranscriptionLabel.swift
//  hyperwhisper
//
//  What every place that names a mode's transcription model draws (option A,
//  December 2026): the logo of the company that MADE the model, the model's
//  display name, and a small corner badge saying where it runs — a cloud for
//  HyperWhisper Cloud, a key for the user's own API key, a chip for on-device.
//  The mode card, the status bar, the menu bar's mode list and History rows all
//  build their label from this one value so they cannot drift. Windows and
//  Linux share the same rules in
//  app/shared-dotnet/HyperWhisper.Application/TranscriptionLabel.cs.
//
//  `vendorName` is always the shared cloud STT catalog's `vendorDisplayName`
//  ("SpaceXAI", never "Grok" or "xAI") for a cloud vendor.
//

import CoreData
import Foundation

/// Where a transcription model runs. The raw value is what a History row stores.
enum TranscriptionRoute: String, Sendable, Hashable {
    case onDevice = "onDevice"
    case hyperwhisperCloud = "hyperwhisperCloud"
    case ownKey = "ownKey"
}

struct TranscriptionLabel: Hashable, Sendable {
    let route: TranscriptionRoute
    /// The catalog `vendor` key of the model's maker ("xai", "nvidia", "openai").
    let vendorKey: String
    /// The maker's display name ("SpaceXAI", "NVIDIA").
    let vendorName: String
    let modelId: String
    let modelName: String

    // MARK: - Presentation

    /// The logo under Assets.xcassets/Providers, or nil to draw `monogram`.
    var logoAssetName: String? { Self.logoAssetName(forVendor: vendorKey) }

    /// Gemini's and Cohere's marks are multicolour; every other mark is
    /// single-colour ink drawn as a template so it reads in light and dark.
    var logoIsMulticolor: Bool {
        ["google", "gemini", "cohere"].contains(vendorKey.lowercased())
    }

    var monogram: String { String(vendorName.prefix(1)).uppercased() }

    /// "via HyperWhisper Cloud", "your SpaceXAI key", "on this Mac", in the UI
    /// language. The company name fills the own-key placeholder untranslated.
    var routePhrase: String {
        switch route {
        case .hyperwhisperCloud: return "model.label.route.hyperwhisperCloud".localized
        case .ownKey: return "model.label.route.ownKey".localized(arguments: vendorName)
        case .onDevice: return "model.label.route.thisMac".localized
        }
    }

    /// The hover text: "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud".
    var tooltip: String { "\(modelName) · \(vendorName) · \(routePhrase)" }

    static func logoAssetName(forVendor vendorKey: String) -> String? {
        switch vendorKey.lowercased() {
        case "xai", "grok", "spacexai": return "providerGrok"
        case "openai": return "providerOpenAI"
        case "groq": return "providerGroq"
        case "deepgram": return "providerDeepgram"
        case "elevenlabs": return "providerElevenLabs"
        case "mistral": return "providerMistral"
        case "soniox": return "providerSoniox"
        case "google", "gemini": return "providerGemini"
        case "azure", "microsoft": return "providerMicrosoft"
        case "assemblyai": return "providerAssemblyAI"
        case "nvidia": return "providerNvidia"
        case "cohere": return "providerCohere"
        case "apple": return "providerApple"
        default: return nil  // Meta, Qwen: no mark ships; draw the monogram.
        }
    }

    // MARK: - From a mode

    static func forMode(_ mode: Mode, localDisplayName: String? = nil) -> TranscriptionLabel {
        forMode(
            model: mode.model,
            cloudProvider: mode.cloudProvider,
            cloudAccuracyTier: mode.cloudAccuracyTier,
            cloudTranscriptionModel: mode.cloudTranscriptionModel,
            localDisplayName: localDisplayName
        )
    }

    static func forMode(_ snapshot: ModeSnapshot, localDisplayName: String? = nil) -> TranscriptionLabel {
        forMode(
            model: snapshot.rawModel,
            cloudProvider: snapshot.rawCloudProvider,
            cloudAccuracyTier: snapshot.cloudAccuracyTier,
            cloudTranscriptionModel: snapshot.cloudTranscriptionModel,
            localDisplayName: localDisplayName
        )
    }

    /// The label for a mode's stored fields. `localDisplayName` is the app's
    /// name for an on-device model id; nil keeps the id.
    ///
    /// Cloud vs on-device follows `TranscriptionProviderRouter.selectProvider`
    /// exactly: a nil or blank model is a legacy/imported cloud mode, `cloud`
    /// (any case) is cloud, anything else is that local model.
    static func forMode(
        model: String?,
        cloudProvider: String?,
        cloudAccuracyTier: String?,
        cloudTranscriptionModel: String?,
        localDisplayName: String?
    ) -> TranscriptionLabel {
        let modelId = (model ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard modelId.isEmpty || modelId.lowercased() == "cloud" else {
            return forLocalModel(modelId, displayName: localDisplayName)
        }
        return forCloud(
            cloudProvider: cloudProvider,
            cloudAccuracyTier: cloudAccuracyTier,
            cloudTranscriptionModel: cloudTranscriptionModel
        )
    }

    /// A blank or `hyperwhisper` provider is HyperWhisper Cloud: the vendor and
    /// model come from the accuracy tier and the chosen model (the tier default
    /// when the tier does not offer the stored model, which is what the router
    /// sends). Anything else is the user's own key for that vendor.
    static func forCloud(
        cloudProvider: String?,
        cloudAccuracyTier: String?,
        cloudTranscriptionModel: String?
    ) -> TranscriptionLabel {
        let catalog = CloudSTTCatalog.shared
        let provider = CloudProvider.effectiveModeStorageValue(cloudProvider)
        let storedModel = cloudTranscriptionModel?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""

        if provider == CloudProvider.hyperwhisper.rawValue {
            let tierCase = CloudAccuracyTier.fromStorageValue(cloudAccuracyTier)
            let tier = tierCase.rawValue
            guard let entry = catalog.entry(byId: tier) else {
                return TranscriptionLabel(
                    route: .hyperwhisperCloud, vendorKey: "hyperwhisper", vendorName: "HyperWhisper",
                    modelId: storedModel, modelName: "HyperWhisper Cloud"
                )
            }
            // The id the router sends: the stored model when this tier offers
            // it for dictation, else the tier default.
            let modelId = HyperWhisperCloudProvider.resolvedSTTModelId(tier: tierCase, storedModelId: storedModel)
            let name = catalog.model(forEntryId: entry.id, modelId: modelId)?.displayName
            return TranscriptionLabel(
                route: .hyperwhisperCloud,
                vendorKey: entry.vendor,
                vendorName: vendorDisplayName(of: entry),
                modelId: modelId,
                modelName: (name?.isEmpty == false ? name : nil) ?? entry.displayName
            )
        }

        let key = providerKey(provider)
        let candidates = catalog.providers.filter { entry in
            providerKey(entry.sttProvider ?? "") == key || providerKey(entry.vendor) == key
        }
        let entry = candidates.first(where: { $0.access?.byokEligible == true }) ?? candidates.first
        guard let entry else {
            let name = CloudProvider.parse(provider)?.displayName ?? provider.capitalized
            return TranscriptionLabel(
                route: .ownKey, vendorKey: provider, vendorName: name,
                modelId: storedModel, modelName: storedModel.isEmpty ? name : storedModel
            )
        }
        let modelId = storedModel.isEmpty ? catalog.defaultModelId(forEntryId: entry.id) : storedModel
        let resolved = cloudSttResolveModelAlias(modelId: modelId, provider: provider)
        let name = catalog.model(forEntryId: entry.id, modelId: modelId)?.displayName
            ?? catalog.model(forEntryId: entry.id, modelId: resolved)?.displayName
        return TranscriptionLabel(
            route: .ownKey,
            vendorKey: entry.vendor,
            vendorName: vendorDisplayName(of: entry),
            modelId: entry.id == CloudProvider.soniox.rawValue ? resolved : modelId,
            modelName: (name?.isEmpty == false ? name : nil) ?? (modelId.isEmpty ? entry.displayName : modelId)
        )
    }

    /// The label for the tier and X-STT-Model a HyperWhisper Cloud call
    /// reports it sent (`TranscriptionOutcome.sentAccuracyTier/sentModelId`);
    /// nil when the call reported none (every other provider).
    static func forSentCloudModel(accuracyTier: String?, modelId: String?) -> TranscriptionLabel? {
        guard let accuracyTier, let modelId else { return nil }
        return forCloud(
            cloudProvider: CloudProvider.hyperwhisper.rawValue,
            cloudAccuracyTier: accuracyTier,
            cloudTranscriptionModel: modelId
        )
    }

    /// The label for the model that really answered (#3388). HyperWhisper Cloud
    /// can answer with another provider than the mode asks for: a backup after
    /// a failure (the reported name then ends in "(fallback from …)"), a sibling
    /// when a region cannot reach the chosen provider, or the replacement of a
    /// retired model (both without the note).
    /// `reported` is its `X-STT-Provider` header, "deepgram/nova-3-general".
    /// Returns self when the asked provider answered, when nothing was reported,
    /// and for every route but HyperWhisper Cloud. The .NET twin is
    /// `TranscriptionLabels.ForAnswer`.
    func forAnswer(reported: String?) -> TranscriptionLabel {
        guard route == .hyperwhisperCloud, let reported else { return self }
        let note = reported.range(of: "(fallback from ")
        let served = (note.map { String(reported[..<$0.lowerBound]) } ?? reported)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let parts = served.split(separator: "/", maxSplits: 1, omittingEmptySubsequences: false).map(String.init)
        guard let provider = parts.first, !provider.isEmpty else { return self }
        let servedModel = parts.count > 1 ? parts[1] : ""

        let catalog = CloudSTTCatalog.shared
        let key = Self.providerKey(provider)
        let candidates = catalog.providers.filter { Self.providerKey($0.sttProvider ?? "") == key }
        let entry = candidates.first { catalog.model(forEntryId: $0.id, modelId: servedModel) != nil }
            ?? candidates.first
        let answeredBy = entry.map { Self.vendorDisplayName(of: $0) } ?? provider
        let name = entry.flatMap { catalog.model(forEntryId: $0.id, modelId: servedModel)?.displayName } ?? ""
        // Without the note, the same company counts only when the catalog knows
        // the served model under another name ("Whisper" is served as GPT
        // Transcribe): the header may spell the model that was asked for in
        // another way than the catalog does.
        if note == nil {
            guard let entry else { return self }
            let sameCompany = entry.vendor.lowercased() == vendorKey.lowercased()
            if sameCompany, name.isEmpty || name == modelName { return self }
        }
        return TranscriptionLabel(
            route: .hyperwhisperCloud,
            vendorKey: entry?.vendor ?? provider,
            vendorName: answeredBy,
            modelId: servedModel,
            modelName: !name.isEmpty ? name : (servedModel.isEmpty ? answeredBy : servedModel)
        )
    }

    /// An on-device model. The vendor follows the model family.
    static func forLocalModel(_ modelId: String, displayName: String? = nil) -> TranscriptionLabel {
        let vendor = localVendor(forModelId: modelId)
        let name = displayName?.trimmingCharacters(in: .whitespacesAndNewlines)
        return TranscriptionLabel(
            route: .onDevice,
            vendorKey: vendor.key,
            vendorName: vendor.name,
            modelId: modelId,
            modelName: (name?.isEmpty == false ? name : nil) ?? modelId
        )
    }

    /// NVIDIA for Parakeet, Nemotron and Canary; Cohere; Apple for Apple
    /// Speech; Qwen for Qwen3 ASR; OpenAI for every Whisper size.
    static func localVendor(forModelId modelId: String) -> (key: String, name: String) {
        let id = modelId.lowercased()
        if id.hasPrefix("parakeet") || id.hasPrefix("nemotron") || id.hasPrefix("canary") {
            return ("nvidia", "NVIDIA")
        }
        if id.hasPrefix("cohere") || CohereTranscribeModels.isCohereModel(id) { return ("cohere", "Cohere") }
        if id.hasPrefix("apple") { return ("apple", "Apple") }
        if id.hasPrefix("qwen") { return ("qwen", "Qwen") }
        return ("openai", "OpenAI")
    }

    // MARK: - History

    /// The label a saved History row draws, or nil for a row saved before the
    /// model was stored: it keeps its old provider label and nothing is guessed.
    static func forHistory(_ transcript: Transcript) -> TranscriptionLabel? {
        fromStored(
            route: transcript.value(forKey: "transcriptionRoute") as? String,
            vendorKey: transcript.value(forKey: "transcriptionVendor") as? String,
            modelId: transcript.value(forKey: "transcriptionModelId") as? String,
            modelName: transcript.value(forKey: "transcriptionModelName") as? String
        )
    }

    static func fromStored(route: String?, vendorKey: String?, modelId: String?, modelName: String?) -> TranscriptionLabel? {
        guard let route = route.flatMap({ TranscriptionRoute(rawValue: $0.trimmingCharacters(in: .whitespaces)) }) else {
            return nil
        }
        let id = modelId?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let name = modelName?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        guard !id.isEmpty || !name.isEmpty else { return nil }
        let key = vendorKey?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return TranscriptionLabel(
            route: route,
            vendorKey: key,
            vendorName: vendorDisplayName(forVendorKey: key),
            modelId: id,
            modelName: name.isEmpty ? id : name
        )
    }

    /// Writes the label onto a new History row (Core Data model v31).
    func stamp(on transcript: NSManagedObject) {
        transcript.setValue(route.rawValue, forKey: "transcriptionRoute")
        transcript.setValue(vendorKey, forKey: "transcriptionVendor")
        transcript.setValue(modelId, forKey: "transcriptionModelId")
        transcript.setValue(modelName, forKey: "transcriptionModelName")
    }

    /// The label of the row's mode, stamped when a transcription completes
    /// without the pipeline's own label (`TranscriptionResult.modeLabel`).
    /// The row's mode is resolved the way the recording flow names it: new
    /// rows store only the mode NAME (`Transcript.mode`) and no
    /// `modeRelationship`, so the relationship is tried first and then the
    /// name. On-device names use the provider string the row already stores
    /// ("Tiny (Multilingual)", "Parakeet TDT"), the name the pipeline reports.
    static func stampFromMode(on transcript: Transcript, transcriptionProvider: String?) {
        guard let mode = resolveMode(of: transcript) else { return }
        forMode(mode, localDisplayName: transcriptionProvider).stamp(on: transcript)
    }

    /// The row's mode: its relationship, else the mode with its stored name,
    /// fetched in the row's own context. Call on that context's queue.
    static func resolveMode(of transcript: Transcript) -> Mode? {
        if let mode = transcript.modeRelationship { return mode }
        guard let name = transcript.mode, !name.isEmpty,
              let context = transcript.managedObjectContext else { return nil }
        let request: NSFetchRequest<Mode> = Mode.fetchRequest()
        request.predicate = NSPredicate(format: "name == %@", name)
        request.fetchLimit = 1
        return try? context.fetch(request).first
    }

    // MARK: - Vendor names

    static func vendorDisplayName(forVendorKey key: String) -> String {
        if let entry = CloudSTTCatalog.shared.providers.first(where: {
            $0.vendor.caseInsensitiveCompare(key) == .orderedSame
        }) {
            return vendorDisplayName(of: entry)
        }
        switch key.lowercased() {
        case "nvidia": return "NVIDIA"
        case "openai": return "OpenAI"
        case "cohere": return "Cohere"
        case "apple": return "Apple"
        case "qwen": return "Qwen"
        default: return key
        }
    }

    private static func vendorDisplayName(of entry: CloudSTTCatalog.Entry) -> String {
        if let name = entry.vendorDisplayName, !name.isEmpty { return name }
        return entry.vendorLabel
    }

    private static func providerKey(_ value: String) -> String {
        String(value.lowercased().filter { $0.isLetter || $0.isNumber })
    }
}
