//
//  AppleSiliconSpeechEngine.swift
//  hyperwhisper
//
//  FluidAudio refuses to load Parakeet and Nemotron on an Intel Mac
//  (`ASRError.unsupportedPlatform`), so a download or a Re-download can never
//  help there (#3140). One place for that rule and its message, which is the one
//  the local LLM rows already show.
//

import Foundation

enum AppleSiliconSpeechEngine {
    private static var reason: String { "modelLibrary.local.requiresAppleSilicon".localized }

    /// The Model Library status of a Parakeet or Nemotron row. On Intel the row
    /// says why it cannot run, whatever is on disk; elsewhere it keeps `status`.
    static func rowStatus(_ status: LibraryModelStatus, capability: SystemCapability) -> LibraryModelStatus {
        capability.isAppleSiliconHardware ? status : .error(reason)
    }

    /// A saved mode can refer to an unsupported model whether or not its files exist.
    static func modeNotice(for modelId: String, capability: SystemCapability = .current) -> String? {
        guard !capability.isAppleSiliconHardware,
              ParakeetModelManager.Constants.canonicalModelId(for: modelId) != nil
                || NemotronModelManager.Constants.canonicalModelId(for: modelId) != nil else { return nil }
        return reason
    }

    /// Throws before a load that cannot succeed on this Mac. The model files are
    /// fine, so the caller must not mark them broken.
    static func requireSupported(provider: String, capability: SystemCapability) throws {
        guard capability.isAppleSiliconHardware else {
            throw TranscriptionError.providerNotAvailable(provider: provider, reason: reason)
        }
    }

    /// True for the error `requireSupported` throws: an expected state of the
    /// Mac, not a fault to report.
    static func isUnsupported(_ error: Error) -> Bool {
        guard case .providerNotAvailable(let provider, let given)? = error as? TranscriptionError,
              provider == "Parakeet" || provider == "Nemotron" else { return false }
        return given == reason
    }
}
