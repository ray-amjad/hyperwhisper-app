//
//  ModeEditorDefaults.swift
//  HyperWhisper
//
//  Pure seeds for the CREATE branch of ModeEditorView (issue #873), the
//  order the On-device picker lists installed models in, and the EDIT
//  branch's handling of a stored model that is not installed (issue #1434).
//

import Foundation

enum ModeEditorDefaults {

    /// The macOS 26 system speech model. `ModesView` lists it whenever
    /// `SpeechTranscriber.isAvailable`, whether or not the user ever chose it.
    static let appleSpeechAnalyzerId = "apple-speech-analyzer"

    // MARK: - Licence

    /// Whether the CREATE seeds treat this Mac as holding a HyperWhisper Cloud
    /// licence: the runtime Cloud gate, plus one launch-window exception.
    ///
    /// The runtime gate is `LicenseManager.getTranscriptionIdentifier().isLicensed`
    /// — `licenseStatus == .active` AND a non-empty stored key. Every Cloud
    /// path refuses without it (`HyperWhisperCloudEntitlement.requireLicense`).
    /// `storedKey` is the same non-retrying read that gate makes, and
    /// `.present` is exactly its "non-empty key". So `.active` with the key
    /// `.missing` (a failed Keychain write) or `.unavailable` (an unreadable
    /// Keychain) is NOT licensed, and neither is any status with an
    /// unreadable Keychain: Cloud would throw on the first dictation.
    ///
    /// The exception is `.trial` with a stored key. `licenseStatus` starts at
    /// `.trial` and a stored key leaves it only when `loadStoredLicense()` (or
    /// a backup import's validation) publishes a verdict. With a cached
    /// verdict inside the 7-day grace that happens before the first await;
    /// without one it takes one validation request, whose every failure maps
    /// to `.invalid` and never back to `.trial`. The window is seconds long,
    /// and a key holder who opens the sheet in it keeps the Cloud seeds
    /// instead of saving an On-device mode they never chose.
    static func treatsLicenseAsActive(
        status: LicenseStatus,
        storedKey: RustLicenseStore.StoredLicenseKeyRead
    ) -> Bool {
        guard case .present = storedKey else { return false }
        let passesRuntimeGate = status == .active
        let launchVerdictPending = status == .trial
        return passesRuntimeGate || launchVerdictPending
    }

    // MARK: - Transcription

    /// Transcription provider a brand-new mode opens on. HyperWhisper Cloud
    /// needs an account key on every request, so an unlicensed user opens on
    /// On-device whenever the list holds a local model; a licensed user, or an
    /// unlicensed one with nothing on the list, keeps the Cloud default.
    ///
    /// On macOS 26 with `SpeechTranscriber` available the list always holds
    /// `apple-speech-analyzer`, so there an unlicensed user always opens on
    /// On-device, even with no model downloaded. Apple Speech needs no key.
    static func initialProvider(licenseActive: Bool, availableModelIds: [String]) -> ProviderType {
        (licenseActive || availableModelIds.isEmpty) ? .cloud : .local
    }

    /// On-device picker order: the non-Whisper models first, in this order,
    /// then Whisper in `WhisperModel` order, then anything unknown by id.
    private static let nonWhisperOrder: [String: Int] = [
        appleSpeechAnalyzerId: 0,
        "parakeet-tdt-0.6b-v3": 1,
        "qwen3-asr-0.6b": 2,
        NemotronModelManager.Constants.latinModelId: 3,
        NemotronModelManager.Constants.multilingualModelId: 4,
        CohereTranscribeModels.nanoModelId: 5,
        CohereTranscribeModels.largeModelId: 6
    ]
    private static let whisperOrder: [String] = WhisperModel.allCases.map { $0.rawValue }

    /// Previously downloaded Parakeet and Nemotron weights cannot run on Intel.
    static func canSelectLocalModel(_ id: String, capability: SystemCapability) -> Bool {
        capability.isAppleSiliconHardware || (
            ParakeetModelManager.Constants.canonicalModelId(for: id) == nil
                && NemotronModelManager.Constants.canonicalModelId(for: id) == nil
        )
    }

    /// Installed model ids in the order the On-device picker lists them.
    static func sortedLocalModelIds(_ ids: [String]) -> [String] {
        let whisperOffset = nonWhisperOrder.count
        func rank(_ id: String) -> Int {
            nonWhisperOrder[id]
                ?? whisperOrder.firstIndex(of: id).map { $0 + whisperOffset }
                ?? Int.max
        }
        return ids.sorted { first, second in
            let firstIndex = rank(first)
            let secondIndex = rank(second)
            if firstIndex != secondIndex { return firstIndex < secondIndex }
            return first < second
        }
    }

    /// Local model a brand-new mode opens on: the first installed model in
    /// picker order, passing over `apple-speech-analyzer` when anything else
    /// is installed. Apple Speech heads the picker but is listed on every
    /// macOS 26 Mac without being chosen, and its first use can download
    /// locale assets; the model the user downloaded is the one they set up.
    /// `"base"` when nothing is installed, as before.
    static func initialLocalModel(availableModelIds: [String]) -> String {
        let sorted = sortedLocalModelIds(availableModelIds)
        return sorted.first(where: { $0 != appleSpeechAnalyzerId }) ?? sorted.first ?? "base"
    }

    /// Language a brand-new mode opens on. Automatic, except on an English-only
    /// local model, where it is `"en"` — what the save path persists for that
    /// model and what the editor itself sets when such a model is picked.
    static func initialLanguage(provider: ProviderType, model: String) -> String {
        isEnglishOnlyModel(provider: provider, model: model) ? "en" : LanguageData.automaticCode
    }

    // MARK: - Edit: the mode's stored model (issue #1434)

    /// What the EDIT sheet opens on for a mode's stored transcription model.
    struct EditModelSelection: Equatable {
        let provider: ProviderType
        let model: String
        /// The stored local model when it is not on the installed list (not
        /// downloaded, or deleted in Model Library); nil otherwise.
        let missingLocalModelId: String?
    }

    /// The EDIT sheet opens on the model the mode STORES, installed or not.
    ///
    /// It used to open on the first installed model when the stored one was
    /// missing (and on Cloud when nothing was installed), so Save with no change
    /// wrote that substitute, and an English-only substitute also rewrote the
    /// language to `en` (issue #1434). The missing id is reported instead, so
    /// the picker can list it as not installed and the sheet can say so.
    ///
    /// The Cloud test is the transcription router's own
    /// (`TranscriptionProviderRouter.selectProvider`): nil becomes `""`, the
    /// value is trimmed, an empty result runs as Cloud, and `"cloud"` matches
    /// in any case. So a nil, empty, whitespace-only or padded/any-case
    /// `"cloud"` model opens on Cloud and Save writes `"cloud"`. None is ever
    /// reported missing, so none gets a bogus "(not installed)" row, a local
    /// substitute, or a `"base"` it never ran as.
    static func editModelSelection(storedModel: String?, availableModelIds: [String]) -> EditModelSelection {
        let stored = storedModel ?? ""
        let routed = stored.trimmingCharacters(in: .whitespacesAndNewlines)
        if routed.isEmpty || routed.lowercased() == "cloud" {
            return EditModelSelection(provider: .cloud, model: stored, missingLocalModelId: nil)
        }
        let missing: String? = availableModelIds.contains(stored) ? nil : stored
        return EditModelSelection(provider: .local, model: stored, missingLocalModelId: missing)
    }

    /// Rows of the On-device Model picker: the missing stored model first (so
    /// the selection always matches a row), then the installed models in
    /// picker order.
    static func localPickerModelIds(availableModelIds: [String], missingLocalModelId: String?) -> [String] {
        let sorted = sortedLocalModelIds(availableModelIds)
        guard let missing = missingLocalModelId, !sorted.contains(missing) else { return sorted }
        return [missing] + sorted
    }

    /// Local model kept when the sheet (re)enters On-device: the current one
    /// if it is installed or is the mode's own missing model, else the first
    /// installed model. Never the missing model for a mode that did not store it.
    static func onDeviceModel(current: String, availableModelIds: [String], missingLocalModelId: String?) -> String {
        if availableModelIds.contains(current) || current == missingLocalModelId {
            return current
        }
        return sortedLocalModelIds(availableModelIds).first ?? current
    }

    /// The `model` value Save persists.
    static func savedModel(provider: ProviderType, model: String, availableModelIds: [String]) -> String {
        if provider == .cloud { return "cloud" }
        return model.isEmpty ? (sortedLocalModelIds(availableModelIds).first ?? "base") : model
    }

    /// The `language` value Save persists for the model it persists.
    static func savedLanguage(provider: ProviderType, savedModel: String, language: String) -> String {
        isEnglishOnlyModel(provider: provider, model: savedModel) ? "en" : language
    }

    // MARK: - Post-processing

    /// Post-processing a brand-new mode opens on. HyperWhisper Cloud
    /// post-processing needs the same account key as Cloud transcription, so a
    /// mode seeded On-device for an unlicensed user opens with post-processing
    /// off — the same as onboarding's On-device path — and its first dictation
    /// needs no key and no extra download. Every other seed keeps Cloud.
    static func initialPostProcessingMode(licenseActive: Bool, availableModelIds: [String]) -> PostProcessingMode {
        initialProvider(licenseActive: licenseActive, availableModelIds: availableModelIds) == .local ? .off : .cloud
    }
}

// MARK: - Name uniqueness (issue #1435)

/// The id and stored name of one Mode, as the editor's name check reads it.
/// A value type so the check runs without a Core Data context.
struct ModeNameEntry: Equatable {
    let id: UUID?
    let name: String?
}

extension ModeEditorDefaults {

    /// Whether the editor's name is already used by another mode, by the same
    /// rule the Local API's `MODE_NAME_TAKEN` uses: `ModeNamePolicy.normalized`
    /// on the candidate, then the shared core's `localApiModeNameConflict`
    /// (trim, then lowercase) against every OTHER mode's stored name.
    ///
    /// - `editing` is the mode being edited (nil when creating). It is left out
    ///   of the comparison by id, and a name equal to its stored name is never
    ///   a conflict — the Local API PATCH checks only when the name changes, so
    ///   a mode that already shares a name (written by an older build) can
    ///   still save its other settings.
    /// - A blank name is not a conflict: the editor already refuses it.
    static func nameIsTaken(
        _ proposedName: String,
        editing: ModeNameEntry?,
        existingModes: [ModeNameEntry]
    ) -> Bool {
        guard let candidate = ModeNamePolicy.normalized(proposedName) else { return false }
        if let editing, candidate == editing.name { return false }
        let otherNames = existingModes
            .filter { entry in
                guard let editing else { return true }
                return entry.id != editing.id
            }
            .compactMap { $0.name }
        return localApiModeNameConflict(candidate: candidate, otherNames: otherNames)
    }
}
