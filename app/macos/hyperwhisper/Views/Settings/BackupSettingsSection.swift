//
//  BackupSettingsSection.swift
//  hyperwhisper
//
//  BACKUP SETTINGS SECTION
//  UI for exporting and importing app settings.
//  Allows users to backup settings to JSON and restore on another device.
//
//  FEATURES:
//  - Section-selectable export (Settings / Modes / Vocabulary + optional API keys / license key).
//    A vocabulary-only export is written in the cross-platform universal v2 .hwbackup.json format.
//  - API keys and the license key are protected with a password: asked for on export, and
//    again on import before anything changes.
//  - Auto-detecting import: the chosen file is pre-parsed and only the sections it actually
//    contains can be restored; absent sections are disabled.
//  - Pre-merge summary for vocabulary (new vs. conflicting words) with skip/replace, shown before
//    anything changes. Vocabulary restore is merge-only — it never deletes an existing word.
//

import SwiftUI

struct BackupSettingsSection: View {
    @ObservedObject private var backupManager = BackupManager.shared
    @EnvironmentObject private var localModelManager: LocalModelManager

    // MARK: - Export State

    /// Section toggles (all ON by default → preserves the prior whole-backup behavior)
    @State private var includeSettings = true
    @State private var includeModes = true
    @State private var includeVocabulary = true
    /// The password sheet of an export that includes keys.
    @State private var showExportPassword = false
    /// The password from that sheet, held only until the sheet has closed and the export starts.
    @State private var exportPassword: String?
    /// Include API keys in export (OFF by default for security)
    @State private var includeAPIKeys = false
    /// Include license key in export (OFF by default)
    @State private var includeLicenseKey = false

    // MARK: - Import State

    /// The file the user picked to import, and what it contains. Non-nil presents the options
    /// sheet; Cancel / Import set it back to nil. Driven by `.sheet(item:)` so the sheet content
    /// always receives the picked file (issue #1398: the `isPresented` + `if let` form drew an
    /// empty sheet).
    @State private var importRequest: BackupImportRequest?

    // MARK: - Result State

    /// Show result alert
    @State private var showResultAlert = false
    /// Result message to display
    @State private var resultMessage = ""
    /// Whether result is success or error
    @State private var resultIsSuccess = false
    /// The import applied, but some BYOK keys did not reach the Keychain. The
    /// alert then must not be titled "Error" over an "Import complete" body.
    @State private var resultIsIncomplete = false

    /// Local-LLM model ids referenced by restored `.local` modes that aren't
    /// downloaded yet (capable hardware only) — drives the re-download prompt.
    @State private var pendingLocalDownloadIds: Set<String> = []
    /// Show the "download local models" prompt after a restore.
    @State private var showLocalDownloadPrompt = false

    private var hasAnyExportSelection: Bool {
        includeSettings || includeModes || includeVocabulary || includeAPIKeys || includeLicenseKey
    }

    var body: some View {
        SettingsSection(title: "settings.section.backup") {
            exportCard

            importCard
        }
        .sheet(item: $importRequest) { request in
            BackupImportOptionsSheet(
                fileName: request.url.lastPathComponent,
                contents: request.contents,
                preview: backupManager.vocabularyMergePreview(at: request.url),
                onCancel: { importRequest = nil },
                unlock: { password in
                    try await backupManager.unlockKeys(at: request.url, password: password)
                },
                onImport: { options, unlockedKeys in
                    // Closed while it was opening the keys: import nothing.
                    guard importRequest?.id == request.id else { return }
                    let url = request.url
                    importRequest = nil
                    Task { await performImport(from: url, options: options, unlockedKeys: unlockedKeys) }
                }
            )
        }
        // The export starts once the sheet is gone, because it opens a save panel.
        .sheet(isPresented: $showExportPassword, onDismiss: {
            guard let password = exportPassword else { return }
            exportPassword = nil
            Task { await exportSettings(password: password) }
        }) {
            BackupExportPasswordSheet(
                onCancel: { showExportPassword = false },
                onExport: { password in
                    exportPassword = password
                    showExportPassword = false
                }
            )
        }
        .alert(resultAlertTitle, isPresented: $showResultAlert) {
            Button("common.ok", role: .cancel) {
                resultIsIncomplete = false
                // Chain the local-model re-download prompt after the result alert so
                // two alerts never contend for presentation.
                if !pendingLocalDownloadIds.isEmpty {
                    showLocalDownloadPrompt = true
                }
            }
        } message: {
            Text(resultMessage)
        }
        .alert("settings.backup.localDownload.title", isPresented: $showLocalDownloadPrompt) {
            Button("settings.backup.localDownload.downloadAll") {
                for id in pendingLocalDownloadIds {
                    localModelManager.downloadModel(id)
                }
                pendingLocalDownloadIds = []
            }
            Button("settings.backup.localDownload.dismiss", role: .cancel) {
                pendingLocalDownloadIds = []
            }
        } message: {
            Text(String(
                format: NSLocalizedString(
                    "settings.backup.localDownload.message",
                    value: "%d of your restored modes use on-device AI models that aren't downloaded yet.",
                    comment: ""
                ),
                pendingLocalDownloadIds.count
            ))
        }
        // Issue #1672: close the sheets and the alerts before a page
        // change removes this view. The file picker is an AppKit panel, which
        // the page change does not wait for.
        .closesPresentationsOnPageChange(
            isPresenting: importRequest != nil || showExportPassword || showResultAlert || showLocalDownloadPrompt
        ) {
            importRequest = nil
            exportPassword = nil
            showExportPassword = false
            showResultAlert = false
            showLocalDownloadPrompt = false
        }
    }

    // MARK: - Export Card

    private var exportCard: some View {
        SettingsCard {
            VStack(spacing: 0) {
                // Export header + button row. The (i) says what a backup
                // holds, and that recordings and transcripts are not in it.
                SettingsActionRow(
                    title: "settings.backup.export.title",
                    info: "settings.backup.info.note",
                    buttonTitle: "settings.backup.export.button",
                    isDisabled: backupManager.isExporting || !hasAnyExportSelection,
                    standalone: false,
                    action: {
                        if includeAPIKeys || includeLicenseKey {
                            showExportPassword = true
                        } else {
                            Task { await exportSettings() }
                        }
                    }
                )

                Divider()

                // Section selection
                SettingsToggleRow(
                    title: "settings.backup.export.section.settings",
                    subtitle: nil,
                    isOn: $includeSettings,
                    standalone: false
                )
                Divider()
                SettingsToggleRow(
                    title: "settings.backup.export.section.modes",
                    subtitle: nil,
                    isOn: $includeModes,
                    standalone: false
                )
                Divider()
                SettingsToggleRow(
                    title: "settings.backup.export.section.vocabulary",
                    subtitle: nil,
                    isOn: $includeVocabulary,
                    standalone: false
                )

                Divider()

                // Include API Keys toggle
                SettingsToggleRow(
                    title: "settings.backup.includeAPIKeys.title",
                    subtitle: "settings.backup.includeAPIKeys.subtitle",
                    isOn: $includeAPIKeys,
                    standalone: false
                )

                Divider()

                // Include License Key toggle
                SettingsToggleRow(
                    title: "settings.backup.includeLicense.title",
                    subtitle: nil,
                    isOn: $includeLicenseKey,
                    standalone: false
                )

                // The password notice when keys will be included
                if includeAPIKeys || includeLicenseKey {
                    Divider()
                    securityWarningView
                }
            }
        }
    }

    // MARK: - Import Card

    private var importCard: some View {
        SettingsCard {
            VStack(spacing: 0) {
                SettingsActionRow(
                    title: "settings.backup.import.title",
                    buttonTitle: "settings.backup.import.button",
                    standalone: false,
                    action: { Task { await selectImportFile() } }
                )
            }
        }
    }

    // MARK: - Security Warning

    private var securityWarningView: some View {
        HStack(spacing: 8) {
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundColor(.orange)
                .font(.caption)
            Text("settings.backup.security.warning")
                .font(.caption)
                .foregroundColor(.orange)
                .fixedSize(horizontal: false, vertical: true)
            Spacer()
        }
        .padding(SettingsLayout.rowPadding)
    }

    // MARK: - Actions

    private func exportSettings(password: String? = nil) async {
        let options = ExportOptions(
            includeSettings: includeSettings,
            includeModes: includeModes,
            includeVocabulary: includeVocabulary,
            includeAPIKeys: includeAPIKeys,
            includeLicenseKey: includeLicenseKey
        )

        let success = await backupManager.exportWithDialog(options: options, password: password)

        if success {
            resultIsSuccess = true
            resultMessage = NSLocalizedString("settings.backup.export.success", value: "Settings exported successfully", comment: "")
            showResultAlert = true
        } else if let error = backupManager.lastError {
            resultIsSuccess = false
            resultMessage = error
            showResultAlert = true
        }
    }

    private var resultAlertTitle: LocalizedStringKey {
        if resultIsSuccess { return "settings.backup.result.success.title" }
        if resultIsIncomplete { return "settings.backup.result.incomplete.title" }
        return "settings.backup.result.error.title"
    }

    private func selectImportFile() async {
        // Present open dialog
        let panel = NSOpenPanel()
        panel.title = NSLocalizedString("settings.backup.import.panel.title", value: "Import Settings", comment: "")
        panel.allowedContentTypes = [.json]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false

        guard let window = NSApp.keyWindow ?? NSApp.mainWindow else { return }
        let response = await panel.beginSheetModal(for: window)

        guard response == .OK, let url = panel.url else { return }

        // Pre-parse the file so the options sheet can auto-detect what it contains.
        guard let contents = backupManager.inspectBackupFile(at: url) else {
            resultIsSuccess = false
            resultMessage = backupManager.lastError ?? NSLocalizedString("settings.backup.import.error.unknown", value: "Import failed", comment: "")
            showResultAlert = true
            return
        }

        importRequest = BackupImportRequest(url: url, contents: contents)
    }

    private func performImport(from url: URL, options: ImportOptions, unlockedKeys: UnlockedBackupKeys?) async {
        let result = await backupManager.importSettings(from: url, options: options, unlockedKeys: unlockedKeys)

        if result.success {
            resultIsSuccess = true
            pendingLocalDownloadIds = result.pendingLocalDownloadModelIds
            // Describe what was actually applied, so a settings-only import does not
            // read as "0 modes, 0 vocabulary items" (#1406).
            resultMessage = result.successMessage(options: options)
        } else if result.partialSuccess {
            resultIsSuccess = false
            pendingLocalDownloadIds = result.pendingLocalDownloadModelIds
            resultMessage = result.errorMessage ?? NSLocalizedString("settings.backup.import.error.unknown", value: "Import failed", comment: "")
        } else {
            resultIsSuccess = false
            resultMessage = result.errorMessage ?? NSLocalizedString("settings.backup.import.error.unknown", value: "Import failed", comment: "")
        }

        // Name every BYOK provider whose key did not reach the Keychain. The
        // rest of the import still applied, but the alert must not read as a
        // clean success while those providers are unconfigured.
        if let apiKeysFailure = result.apiKeysFailureMessage {
            resultIsIncomplete = resultIsSuccess
            resultIsSuccess = false
            resultMessage += "\n\n" + apiKeysFailure
        }

        showResultAlert = true
    }
}

// MARK: - Import Request

/// One pick of a file to import: the file and what it contains. Each pick gets a fresh `id`, so
/// picking the same file again presents the sheet again.
struct BackupImportRequest: Identifiable {
    let id = UUID()
    let url: URL
    let contents: BackupContents
}

// MARK: - Export Password Sheet

/// Asks for the password that protects the keys of an export, typed twice. The password lives
/// in this sheet's own state, which goes away with the sheet.
private struct BackupExportPasswordSheet: View {
    let onCancel: () -> Void
    let onExport: (String) -> Void

    @State private var password = ""
    @State private var repeated = ""

    private var problem: BackupKeyProtection.PasswordProblem? {
        BackupKeyProtection.problem(password: password, repeated: repeated)
    }

    /// Names the problem once the field it is about has text.
    private var problemText: String? {
        switch problem {
        case .tooShort where !password.isEmpty:
            return String(
                format: NSLocalizedString("settings.backup.password.tooShort", value: "Use at least %d characters.", comment: "Backup export password sheet: %d is the minimum length"),
                BackupKeyProtection.minimumPasswordLength
            )
        case .mismatch where !repeated.isEmpty:
            return NSLocalizedString("settings.backup.password.mismatch", value: "The passwords do not match.", comment: "Backup export password sheet")
        default:
            return nil
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                Text("settings.backup.password.title")
                    .font(.headline)
                Text("settings.backup.password.message")
                    .font(.callout)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            VStack(alignment: .leading, spacing: 8) {
                SecureField("settings.backup.password.field", text: $password)
                SecureField("settings.backup.password.repeat", text: $repeated)
                // A space keeps the sheet's height when there is nothing to say.
                Text(verbatim: problemText ?? " ")
                    .font(.caption)
                    .foregroundColor(.red)
            }
            .textFieldStyle(.roundedBorder)

            Text("settings.backup.password.unrecoverable")
                .font(.caption)
                .foregroundColor(.orange)
                .fixedSize(horizontal: false, vertical: true)

            HStack {
                Spacer()
                Button("common.cancel", role: .cancel) { onCancel() }
                    .keyboardShortcut(.cancelAction)
                Button("settings.backup.export.button") { onExport(password) }
                    .buttonStyle(.borderedProminent)
                    .keyboardShortcut(.defaultAction)
                    .disabled(problem != nil)
            }
        }
        .padding(20)
        .frame(width: 420)
        .onDisappear {
            password = ""
            repeated = ""
        }
    }
}

// MARK: - Import Options Sheet

/// Auto-detecting import dialog: shows which sections the chosen file contains, lets the user pick
/// any subset (absent sections are disabled), and — for vocabulary — shows a pre-merge summary plus
/// a skip/replace choice. The "Import" button is the confirmation; nothing changes until it's tapped.
/// Protected keys are opened first: a wrong password keeps the sheet open and changes nothing.
private struct BackupImportOptionsSheet: View {
    let fileName: String
    let contents: BackupContents
    /// (new, conflict) word counts, or nil if not computable.
    let preview: (newCount: Int, conflictCount: Int)?
    let onCancel: () -> Void
    /// Opens the file's protected keys with the typed password.
    let unlock: (String) async throws -> UnlockedBackupKeys
    let onImport: (ImportOptions, UnlockedBackupKeys?) -> Void

    @State private var importSettings: Bool
    @State private var importModes: Bool
    @State private var importVocabulary: Bool
    @State private var importAPIKeys: Bool
    @State private var importLicense: Bool
    @State private var vocabularyConflict: VocabularyConflictResolution = .skip
    @State private var password = ""
    @State private var passwordError: String?
    @State private var isUnlocking = false

    init(fileName: String,
         contents: BackupContents,
         preview: (newCount: Int, conflictCount: Int)?,
         onCancel: @escaping () -> Void,
         unlock: @escaping (String) async throws -> UnlockedBackupKeys,
         onImport: @escaping (ImportOptions, UnlockedBackupKeys?) -> Void) {
        self.fileName = fileName
        self.contents = contents
        self.preview = preview
        self.onCancel = onCancel
        self.unlock = unlock
        self.onImport = onImport
        // Default each section ON when present in the file, OFF (and disabled) when absent.
        _importSettings = State(initialValue: contents.hasSettings)
        _importModes = State(initialValue: contents.hasModes)
        _importVocabulary = State(initialValue: contents.hasVocabulary)
        _importAPIKeys = State(initialValue: contents.hasAPIKeys)
        _importLicense = State(initialValue: contents.hasLicense)
    }

    private var hasAnySelection: Bool {
        (importSettings && contents.hasSettings)
            || (importModes && contents.hasModes)
            || (importVocabulary && contents.hasVocabulary)
            || (importAPIKeys && contents.hasAPIKeys)
            || (importLicense && contents.hasLicense)
    }

    /// Whether a ticked section is in the password-protected part of the file.
    private var needsPassword: Bool {
        (importAPIKeys && contents.apiKeysNeedPassword)
            || (importLicense && contents.licenseNeedsPassword)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                Text("settings.backup.import.title")
                    .font(.headline)
                Text(String(
                    format: NSLocalizedString("settings.backup.import.importing", value: "Importing %@", comment: ""),
                    fileName
                ))
                .font(.caption)
                .foregroundColor(.secondary)
            }

            Text(containsSummary)
                .font(.callout)
                .foregroundColor(.secondary)
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .background(Color.secondary.opacity(0.1))
                .clipShape(RoundedRectangle(cornerRadius: 6))

            VStack(alignment: .leading, spacing: 10) {
                sectionRow("settings.backup.import.section.settings", isOn: $importSettings, present: contents.hasSettings)
                sectionRow("settings.backup.import.section.modes", isOn: $importModes, present: contents.hasModes)
                sectionRow("settings.backup.import.section.vocabulary", isOn: $importVocabulary, present: contents.hasVocabulary)
                sectionRow("settings.backup.import.section.apiKeys", isOn: $importAPIKeys, present: contents.hasAPIKeys)
                sectionRow("settings.backup.import.section.license", isOn: $importLicense, present: contents.hasLicense)
            }
            .disabled(isUnlocking)

            if needsPassword {
                VStack(alignment: .leading, spacing: 8) {
                    Text("settings.backup.import.password.prompt")
                        .font(.caption)
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                    SecureField("settings.backup.password.field", text: $password)
                        .textFieldStyle(.roundedBorder)
                        .disabled(isUnlocking)
                    if let passwordError {
                        Text(verbatim: passwordError)
                            .font(.caption)
                            .foregroundColor(.red)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            }

            // Pre-merge summary + conflict resolution for vocabulary.
            if contents.hasVocabulary, importVocabulary, let preview = preview {
                VStack(alignment: .leading, spacing: 8) {
                    Divider()
                    Text(String(
                        format: NSLocalizedString("settings.backup.import.premerge.summary", value: "Vocabulary: add %d new, %d already exist", comment: ""),
                        preview.newCount,
                        preview.conflictCount
                    ))
                    .font(.caption)
                    .foregroundColor(.secondary)

                    if preview.conflictCount > 0 {
                        Picker(selection: $vocabularyConflict) {
                            Text("settings.backup.conflict.skip").tag(VocabularyConflictResolution.skip)
                            Text("settings.backup.conflict.replace").tag(VocabularyConflictResolution.replace)
                        } label: {
                            Text("settings.backup.import.premerge.conflictLabel")
                        }
                        .pickerStyle(.radioGroup)
                    }
                }
            }

            HStack {
                Spacer()
                if isUnlocking {
                    ProgressView().controlSize(.small)
                }
                Button("common.cancel", role: .cancel) { onCancel() }
                    .keyboardShortcut(.cancelAction)
                Button("settings.backup.import.button") { confirm() }
                    .buttonStyle(.borderedProminent)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!hasAnySelection || isUnlocking || (needsPassword && password.isEmpty))
            }
        }
        .padding(20)
        .frame(width: 420)
        .onDisappear { password = "" }
    }

    private func confirm() {
        let options = buildOptions()
        guard needsPassword else {
            onImport(options, nil)
            return
        }
        let typedPassword = password
        passwordError = nil
        isUnlocking = true
        Task { @MainActor in
            defer { isUnlocking = false }
            do {
                let keys = try await unlock(typedPassword)
                password = ""
                onImport(options, keys)
            } catch BackupKeyProtectionError.wrongPassword {
                passwordError = NSLocalizedString("settings.backup.import.password.wrong", value: "Wrong password. Nothing was imported. Try again.", comment: "Backup import sheet: the password does not open the protected keys")
            } catch {
                passwordError = NSLocalizedString("settings.backup.import.password.unreadable", value: "The protected keys in this file cannot be read. Nothing was imported. Untick them to import the rest.", comment: "Backup import sheet: the protected keys are damaged or in an unknown format")
            }
        }
    }

    private func sectionRow(_ titleKey: LocalizedStringKey, isOn: Binding<Bool>, present: Bool) -> some View {
        HStack(spacing: 8) {
            Toggle(isOn: present ? isOn : .constant(false)) {
                Text(titleKey)
            }
            .toggleStyle(.checkbox)
            .disabled(!present)
            if !present {
                Text("settings.backup.import.section.absent")
                    .font(.caption)
                    .foregroundColor(.secondary)
            }
            Spacer()
        }
        .opacity(present ? 1 : 0.5)
    }

    private var containsSummary: String {
        var parts: [String] = []
        if contents.hasSettings { parts.append(NSLocalizedString("settings.backup.import.section.settings", value: "Settings", comment: "")) }
        if contents.hasModes { parts.append(NSLocalizedString("settings.backup.import.section.modes", value: "Modes", comment: "")) }
        if contents.hasVocabulary {
            parts.append(String(
                format: NSLocalizedString("settings.backup.import.contains.vocabulary", value: "Vocabulary (%d words)", comment: ""),
                contents.vocabularyCount
            ))
        }
        if contents.hasAPIKeys { parts.append(NSLocalizedString("settings.backup.import.section.apiKeys", value: "API keys", comment: "")) }
        if contents.hasLicense { parts.append(NSLocalizedString("settings.backup.import.section.license", value: "License key", comment: "")) }

        let list = parts.isEmpty ? NSLocalizedString("settings.backup.import.contains.none", value: "nothing", comment: "") : parts.joined(separator: ", ")
        return String(
            format: NSLocalizedString("settings.backup.import.contains", value: "This file contains: %@", comment: ""),
            list
        )
    }

    private func buildOptions() -> ImportOptions {
        ImportOptions(
            importSettings: importSettings && contents.hasSettings,
            importModes: importModes && contents.hasModes,
            importVocabulary: importVocabulary && contents.hasVocabulary,
            modeConflict: .replace,
            vocabularyConflict: vocabularyConflict,
            importAPIKeys: importAPIKeys && contents.hasAPIKeys,
            importLicenseKey: importLicense && contents.hasLicense
        )
    }
}

#Preview {
    BackupSettingsSection()
        .frame(width: 600, height: 500)
        .padding()
}
