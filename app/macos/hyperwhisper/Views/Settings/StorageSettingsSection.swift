//
//  StorageSettingsSection.swift
//  hyperwhisper
//
//  Manages the recordings directory controls and auto-delete settings.
//

import SwiftUI
import AppKit

struct StorageSettingsSection: View {
    @EnvironmentObject var settingsManager: SettingsManager

    /// Local state for the auto-delete duration value (for text field binding)
    @State private var autoDeleteValueText: String = ""

    /// Current time for countdown calculation (updates every second)
    @State private var currentTime = Date()

    /// Timer for updating countdown display
    private let countdownTimer = Timer.publish(every: 1, on: .main, in: .common).autoconnect()

    var body: some View {
        SettingsSection(title: "settings.section.storage") {
            // RECORDING LOCATION CARD:
            // Folder, Choose and Show in Finder in one row. The (i) says a new
            // folder only affects new recordings.
            SettingsCard {
                SettingsFolderRow(
                    title: "settings.storage.recordings.title",
                    info: "settings.storage.notice",
                    folderPath: $settingsManager.recordingsFolder,
                    standalone: false,
                    onFolderChange: { url in
                        // A refused folder (read-only, or not creatable)
                        // must say so, not close silently (#1473).
                        if !settingsManager.changeRecordingsFolder(to: url) {
                            settingsManager.presentRecordingsFolderRefusedAlert()
                        }
                    },
                    onShowFolder: {
                        NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: settingsManager.recordingsFolder)
                    }
                )
            }

            // RECORDING FILES CARD:
            // Compression and the safety cap on recording length.
            recordingFilesCard

            // AUTO-DELETE SECTION:
            // Allows users to configure automatic deletion of old recordings
            autoDeleteSection
        }
        .onAppear {
            autoDeleteValueText = String(settingsManager.autoDelete.autoDeleteValue)
        }
    }

    // MARK: - Max Recording Duration

    /// Preset choices for the recording cap, in seconds. 0 = off.
    private static let maxDurationPresets: [Int] = [20 * 60, 60 * 60, 120 * 60, 0]

    /// Compression, then the auto-stop recording cap (Off = no limit).
    private var recordingFilesCard: some View {
        SettingsCard {
            VStack(spacing: 0) {
                SettingsToggleRow(
                    title: "settings.storage.storeAsM4A.title",
                    subtitle: "settings.storage.storeAsM4A.subtitle",
                    isOn: $settingsManager.storeAsM4A,
                    standalone: false
                )

                Divider()

                SettingsPickerRow(
                    title: "settings.storage.maxRecordingDuration.title",
                    subtitle: "settings.storage.maxRecordingDuration.subtitle",
                    selection: $settingsManager.maxRecordingDurationSeconds,
                    options: maxDurationOptions,
                    optionLabel: { Self.maxDurationLabel($0) },
                    standalone: false,
                    pickerWidth: 120
                )
            }
        }
    }

    /// The presets plus, when the stored value isn't one of them (e.g. imported
    /// from another platform's backup), the current value itself so the picker
    /// still displays it instead of showing an empty selection.
    private var maxDurationOptions: [Int] {
        var options = Self.maxDurationPresets
        let current = settingsManager.maxRecordingDurationSeconds
        if !options.contains(current) {
            options.insert(current, at: 0)
        }
        return options
    }

    private static func maxDurationLabel(_ seconds: Int) -> String {
        if seconds == 0 {
            return "settings.storage.maxRecordingDuration.off".localized
        }
        if seconds % 3600 == 0 {
            let hours = seconds / 3600
            if hours == 1 {
                return "settings.storage.maxRecordingDuration.hour".localized
            }
            return String(format: "settings.storage.maxRecordingDuration.hours".localized, hours)
        }
        return String(format: "settings.storage.maxRecordingDuration.minutes".localized, max(1, seconds / 60))
    }

    // MARK: - Auto-Delete Section

    /// Inline auto-delete configuration section
    /// Contains enable toggle, duration settings, and warning about permanent deletion
    private var autoDeleteSection: some View {
        SettingsCard {
            VStack(spacing: 0) {
                // ENABLE TOGGLE:
                // Master switch to enable/disable automatic deletion. The
                // subtitle stays visible: deletion is permanent.
                SettingsToggleRow(
                    title: "history.autoDelete.enable.title",
                    subtitle: "history.autoDelete.enable.subtitle",
                    isOn: $settingsManager.autoDelete.autoDeleteEnabled,
                    standalone: false
                )

                // DURATION CONFIGURATION:
                // Only shown when auto-delete is enabled
                if settingsManager.autoDelete.autoDeleteEnabled {
                    Divider()

                    HStack(spacing: 12) {
                        Text(localized: "history.autoDelete.duration.prefix")
                            .foregroundColor(.secondary)

                        // Value text field
                        TextField("30", text: $autoDeleteValueText)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 60)
                            .multilineTextAlignment(.center)
                            .onChange(of: autoDeleteValueText) { newValue in
                                // Filter to only allow numbers
                                let filtered = newValue.filter { $0.isNumber }
                                if filtered != newValue {
                                    autoDeleteValueText = filtered
                                }
                                // Update settings if valid number
                                if let intValue = Int(filtered), intValue > 0 {
                                    settingsManager.autoDelete.setAutoDeleteValue(intValue)
                                    // Above the unit's maximum: show the clamped value (#2077)
                                    let stored = settingsManager.autoDelete.autoDeleteValue
                                    if stored != intValue {
                                        autoDeleteValueText = String(stored)
                                    }
                                } else if !filtered.isEmpty,
                                          filtered.allSatisfy({ ("0"..."9").contains($0) }),
                                          filtered.contains(where: { $0 != "0" }) {
                                    // ASCII digits Int cannot hold: clamp to the maximum
                                    settingsManager.autoDelete.setAutoDeleteValue(Int.max)
                                    autoDeleteValueText = String(settingsManager.autoDelete.autoDeleteValue)
                                }
                            }
                            .onSubmit {
                                // Clamp to 1...the unit's maximum, and show what was stored
                                if let intValue = Int(autoDeleteValueText) {
                                    settingsManager.autoDelete.setAutoDeleteValue(intValue)
                                    autoDeleteValueText = String(settingsManager.autoDelete.autoDeleteValue)
                                } else {
                                    // Reset to current value if invalid
                                    autoDeleteValueText = String(settingsManager.autoDelete.autoDeleteValue)
                                }
                            }

                        // Time unit picker
                        Picker("", selection: $settingsManager.autoDelete.autoDeleteTimeUnit) {
                            ForEach(AutoDeleteTimeUnit.allCases, id: \.self) { unit in
                                Text(unit.localizedName).tag(unit)
                            }
                        }
                        .pickerStyle(.menu)
                        .frame(width: 100)
                        .labelsHidden()
                        .onChange(of: settingsManager.autoDelete.autoDeleteTimeUnit) { _ in
                            // A unit switch can clamp the value (#2077)
                            autoDeleteValueText = String(settingsManager.autoDelete.autoDeleteValue)
                        }

                        Spacer()
                    }
                    .padding(SettingsLayout.rowPadding)

                    // NEXT CLEANUP COUNTDOWN:
                    // Shows when the next automatic cleanup will run
                    if let nextCleanup = settingsManager.autoDelete.cleanupService?.nextCleanupDate {
                        Divider()

                        HStack(spacing: 8) {
                            Image(systemName: "clock")
                                .font(.caption)
                                .foregroundColor(.secondary)
                            Text(countdownText(to: nextCleanup))
                                .font(.caption)
                                .foregroundColor(.secondary)
                                .monospacedDigit()
                            Spacer()
                        }
                        .padding(SettingsLayout.rowPadding)
                        .onReceive(countdownTimer) { _ in
                            currentTime = Date()
                        }
                    }
                }
            }
        }
    }

    // MARK: - Countdown Formatting

    /// Short, localized units ("2m 30s", "1h 5m"), at most two of them.
    private static let countdownFormatter: DateComponentsFormatter = {
        let formatter = DateComponentsFormatter()
        formatter.unitsStyle = .abbreviated
        formatter.allowedUnits = [.hour, .minute, .second]
        formatter.maximumUnitCount = 2
        return formatter
    }()

    /// "Next check: 2m 30s", or "Next check: now" once the time has come.
    private func countdownText(to date: Date) -> String {
        let remaining = date.timeIntervalSince(currentTime)
        guard remaining >= 1, let duration = Self.countdownFormatter.string(from: remaining.rounded(.down)) else {
            return "settings.storage.autoDelete.nextCheck.now".localized
        }
        return "settings.storage.autoDelete.nextCheck".localized(arguments: duration)
    }
}

// MARK: - Folder Row

private struct SettingsFolderRow: View {
    let title: LocalizedStringKey
    let info: LocalizedStringKey?
    @Binding var folderPath: String
    var standalone: Bool
    var onFolderChange: (URL) -> Void
    var onShowFolder: () -> Void

    var body: some View {
        HStack(spacing: 12) {
            Text(title)
                .font(.headline)

            Spacer(minLength: 12)

            Text(truncatedPath)
                .font(.system(.body, design: .monospaced))
                .foregroundColor(.secondary)
                .lineLimit(1)
                .truncationMode(.middle)
                .frame(maxWidth: 220, alignment: .trailing)

            Button(LocalizedStringKey("settings.storage.choose.button")) {
                selectFolder()
            }

            Button(action: onShowFolder) {
                Image(systemName: "folder")
            }
            .help(LocalizedStringKey("settings.storage.showFolder.button"))
            .accessibilityLabel(Text(LocalizedStringKey("settings.storage.showFolder.button")))

            if let info {
                InfoTooltipButton(text: info)
            }
        }
        .padding(SettingsLayout.rowPadding)
        .applyConditionalBackground(standalone: standalone)
    }

    private var truncatedPath: String {
        let path = folderPath
        let homeDir = FileManager.default.homeDirectoryForCurrentUser.path
        if path.hasPrefix(homeDir) {
            return path.replacingOccurrences(of: homeDir, with: "~")
        }
        return path
    }

    /// Shows folder selection dialog asynchronously to prevent UI freezing
    ///
    /// ASYNC PATTERN:
    /// - Uses panel.begin() instead of panel.runModal() to avoid blocking the main thread
    /// - The panel.runModal() synchronous call can make the UI appear frozen/hung
    /// - panel.begin() presents the dialog and returns immediately
    /// - The completion handler is called when the user makes a selection
    ///
    /// This ensures the app remains responsive while the file picker is open
    private func selectFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.allowsMultipleSelection = false
        panel.prompt = "settings.storage.dialog.select".localized
        panel.message = "settings.storage.dialog.message".localized
        panel.directoryURL = URL(fileURLWithPath: folderPath)

        // ASYNC PRESENTATION:
        // Use begin() instead of runModal() to prevent blocking the main thread
        // This keeps the UI responsive while the panel is open
        panel.begin { response in
            // COMPLETION HANDLER:
            // Called when user clicks "Select" (.OK) or "Cancel" (.cancel)
            if response == .OK, let url = panel.url {
                onFolderChange(url)
            }
        }
    }
}
