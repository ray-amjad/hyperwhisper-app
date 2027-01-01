//
//  InlineErrorToastLayoutTests.swift
//  hyperwhisperTests
//
//  Measure the kept-transcript messages at the width left by the actual
//  icon, countdown and translated Settings button in each locale.
//

import AppKit
import SwiftUI
import Testing
@testable import HyperWhisper

@MainActor
@Suite("Inline error toast shows the whole kept-transcript message (#1563)")
struct InlineErrorToastLayoutTests {

    @Test func aMissingModelOffersADirectDownloadDestination() throws {
        let failure = TranscriptionError.modelNotDownloaded(model: "Tiny (Multilingual)", mode: "Notes")
        let action = try #require(InlineErrorToast.Action.forError(failure, modelID: "tiny"))
        #expect(action == .modelLibrary("tiny"))
        #expect(action.title == "transcription.error.openModelLibrary".localized)
        let state = AppState()
        var shown = false
        InlineErrorToastManager.perform(action, appState: state) { shown = true }
        #expect(shown)
        #expect(state.selectedNavigationItem == .modelLibrary)
        #expect(state.modelLibraryFocus == "tiny")
        #expect(InlineErrorToast.Action.forError(failure) == .modelLibrary("Tiny (Multilingual)"))
        #expect(InlineErrorToast.Action.forError(.modelNotDownloaded()) == .modelLibrary(nil))
        #expect(InlineErrorToast.Action.forError(.apiKeyMissing()) == .settings)
        #expect(InlineErrorToast.Action.forError(.noSpeechDetected()) == nil)
    }

    @Test func theDialogDoesNotReplaceTheTypedToastWithAPlainMessage() throws {
        let flow = try ProductionSource.code(of: "app/macos/hyperwhisper/Managers/AudioRecording/RecordingFlow/RecordingTranscriptionFlow+ErrorHandling.swift")
        #expect(flow.contains("showInlineError(typed, modelID: modeIdentity?.localEngine)"))
        #expect(flow.contains("showInlineError(typed, modelID: transcriptionMode.model)"))
        let dialog = try ProductionSource.code(of: "app/macos/hyperwhisper/Views/RecordingDialog.swift")
        #expect(dialog.contains("guard !appState.lastTranscriptionHasModelToast else { return }"))

        let state = AppState()
        state.lastTranscriptionHasModelToast = true
        state.lastTranscription = "Next transcript"
        #expect(!state.lastTranscriptionHasModelToast)
    }

    /// One hosting view, reused for every measurement: a fresh `NSHostingView`
    /// per string made the suite hold the main actor for ~30 s on CI.
    private static let host = NSHostingView(rootView: AnyView(EmptyView()))

    /// The SwiftUI fitting size of a view.
    private static func fittingSize<V: View>(_ view: V) -> CGSize {
        host.rootView = AnyView(view)
        host.layout()
        return host.fittingSize
    }

    /// Height SwiftUI gives `text` in the toast's message font at `width`,
    /// with or without the production line limit.
    private static func messageHeight(_ text: String, width: CGFloat, lineLimit: Int? = nil) -> CGFloat {
        fittingSize(
            Text(text)
                .font(InlineErrorToast.messageFont)
                .multilineTextAlignment(.center)
                .lineLimit(lineLimit)
                .fixedSize(horizontal: false, vertical: true)
                .frame(width: width)
        ).height
    }

    private static let plainWidth = InlineErrorToast.toastWidth
        - 2 * InlineErrorToast.horizontalPadding
        - fittingSize(InlineErrorToast.warningIcon).width
        - InlineErrorToast.countdownWidth
        - 2 * InlineErrorToast.itemSpacing

    private static func widthWithSettings(_ table: [String: String]) throws -> CGFloat {
        let title = try #require(table["common.open.settings"])
        let button = fittingSize(InlineErrorToast.settingsButtonLabel(title)).width
        return plainWidth - button - InlineErrorToast.itemSpacing
    }

    /// Height of one line of the message font.
    private static let oneLineHeight = messageHeight("Ag", width: 1000)

    /// The providers whose pre-flight can fail with the provider-naming toast.
    /// `TranscriptionProviderRouter.checkPostProcessingProviderHealth` skips the
    /// check for HyperWhisper Cloud and for providers that need none, and sends
    /// Local LLM to `.localRuntimeUnavailable` (its own toast, checked below).
    private static let preflightToastProviders = PostProcessingProvider.allCases.filter {
        $0 != .hyperwhisper && $0 != .localLLM && $0.requiresHealthCheck
    }

    /// Every "raw transcript was kept" toast, with whether it shows Open Settings.
    private static func keptTranscriptToasts(in table: [String: String]) throws -> [(message: String, showSettingsButton: Bool)] {
        let localize: (String) -> String = { key in
            #expect(table[key] != nil, "Missing \(key)")
            return table[key] ?? key
        }

        let local = TranscriptionError.localRuntimeUnavailable(reason: "test")
        var toasts: [(String, Bool)] = [
            (try #require(table["transcription.error.localRuntimeUnavailable"]), local.showSettingsButton)
        ]
        let preflightErrors: [TranscriptionError] = [
            .unauthorized(provider: "provider"),
            .transientNetwork(details: "Provider unreachable"),
            .modelNotDownloaded(),
            .providerNotAvailable(provider: "provider", reason: "Provider health check failed"),
        ]
        for provider in preflightToastProviders {
            for error in preflightErrors {
                let message = try #require(TranscriptionPipeline.postProcessingPreflightToastMessage(
                    for: error,
                    providerDisplayName: provider.displayName,
                    localize: localize
                ))
                toasts.append((message, error.showSettingsButton))
            }
        }
        return toasts
    }

    /// The toasts under test are the kept-transcript ones, and the toast the
    /// issue captured ("OpenAI rejected your API key — yo...") really needs a
    /// second line, so the old one-line layout did cut it. Shorter ones (no
    /// Settings button, a short provider name) may fit one line; that is fine.
    @Test func theIssuesToastNeedsMoreThanOneLine() throws {
        let url = ProductionSource.url("app/macos/hyperwhisper/Localizations/Base.lproj/Localizable.strings")
        let table = try #require(NSDictionary(contentsOf: url) as? [String: String])
        let toasts = try Self.keptTranscriptToasts(in: table)
        #expect(toasts.count == 1 + 4 * Self.preflightToastProviders.count)
        for toast in toasts {
            #expect(toast.message.contains("your raw transcript was kept"), "\(toast.message)")
        }
        let issueToast = try #require(toasts.first {
            $0.message == "OpenAI rejected your API key — your raw transcript was kept."
        })
        #expect(issueToast.showSettingsButton)
        let oneLine = Self.oneLineHeight
        let width = try Self.widthWithSettings(table)
        #expect(Self.messageHeight(issueToast.message, width: width) > oneLine * 1.5)
    }

    @Test func everyKeptTranscriptToastFitsThreeLinesInEveryLocale() throws {
        let limit = InlineErrorToast.messageLineLimit
        #expect(limit == 3)
        let innerHeight = InlineErrorToast.toastHeight - 2 * InlineErrorToast.verticalPadding
        let locales = try ProductionSource.localeDirectories()
        #expect(locales.count == 40)
        for locale in locales {
            let url = locale.appendingPathComponent("Localizable.strings")
            let table = try #require(NSDictionary(contentsOf: url) as? [String: String])
            let withSettings = try Self.widthWithSettings(table)
            for toast in try Self.keptTranscriptToasts(in: table) {
                let width = toast.showSettingsButton ? withSettings : Self.plainWidth
                let full = Self.messageHeight(toast.message, width: width)
                let limited = Self.messageHeight(toast.message, width: width, lineLimit: limit)
                #expect(full <= limited && full <= innerHeight, "\(locale.lastPathComponent) \(toast.message)")
            }
        }
    }
}
