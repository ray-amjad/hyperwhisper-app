//
//  ShortcutsSettingsSection.swift
//  hyperwhisper
//

import SwiftUI
import KeyboardShortcuts

struct ShortcutsSettingsSection: View {
    @EnvironmentObject var settingsManager: SettingsManager

    @State private var toggleUsesRightCommand = KeyboardShortcuts.Name.toggleUsesRightCommand
    @State private var showResetShortcutsConfirmation = false

    var body: some View {
        SettingsSection(title: "settings.section.shortcuts") {
            shortcutCard
            pushToTalkCard
            resetRow
        }
        .onReceive(NotificationCenter.default.publisher(for: .shortcutDidChange)) { _ in
            toggleUsesRightCommand = KeyboardShortcuts.Name.toggleUsesRightCommand
        }
    }

    private var shortcutCard: some View {
        SettingsCard {
            VStack(spacing: 0) {
                SettingsShortcutRow(
                    systemImage: "mic.circle",
                    title: "settings.shortcuts.toggleRecording.title",
                    standalone: false
                ) {
                    if !toggleUsesRightCommand {
                        KeyboardShortcuts.Recorder(for: .toggleRecordingWithTranscription) { _ in
                            NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                        }
                    }
                    Picker(selection: Binding(
                        get: { toggleUsesRightCommand },
                        set: { useRightCommand in
                            guard useRightCommand != toggleUsesRightCommand else { return }
                            KeyboardShortcuts.setShortcut(
                                useRightCommand ? KeyboardShortcuts.Shortcut(.rightCommand, modifiers: []) : nil,
                                for: .toggleRecordingWithTranscription
                            )
                            NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                        }
                    )) {
                        Text(PushToTalkMode.custom.localizedName).tag(false)
                        Text(PushToTalkMode.rightCommand.localizedName).tag(true)
                            .disabled(settingsManager.pushToTalkMode == .rightCommand)
                    } label: {
                        Text("settings.shortcuts.toggleRecording.title")
                    }
                    .labelsHidden()
                    .pickerStyle(.menu)
                    .frame(width: 180)
                }

                Divider()

                SettingsShortcutRow(
                    systemImage: "xmark.circle",
                    title: "settings.shortcuts.cancelRecording.title",
                    standalone: false
                ) {
                    NormalizedShortcutRecorder(name: .cancelRecording)
                }

                Divider()

                // The subtitle stays: without it the title reads as if the
                // shortcut worked at any time.
                SettingsShortcutRow(
                    systemImage: "command",
                    title: "settings.shortcuts.changeMode.title",
                    subtitle: "settings.shortcuts.changeMode.subtitle",
                    standalone: false
                ) {
                    KeyboardShortcuts.Recorder(for: .changeMode)
                }
            }
        }
    }

    // MARK: - Push to Talk Card

    /// Separate card for Push to Talk settings
    /// PUSH TO TALK FEATURE - FLEXIBLE MODE SYSTEM
    /// Hybrid approach supporting:
    /// - Disabled: No Push to Talk
    /// - FN/Control/Command: Bare modifier keys (requires Accessibility permission)
    /// - Custom: Use KeyboardShortcuts recorder for any key combo
    private var pushToTalkCard: some View {
        SettingsCard {
            VStack(spacing: 0) {
                // Main enable/disable toggle
                SettingsToggleRow(
                    title: "settings.shortcuts.pushToTalk.enable.title",
                    info: "settings.shortcuts.pushToTalk.enable.subtitle",
                    isOn: Binding(
                        get: { settingsManager.pushToTalkMode != .disabled },
                        set: { isEnabled in
                            settingsManager.setPushToTalkEnabled(isEnabled)
                            // The remembered key may have been reassigned while PTT was off.
                            if toggleUsesRightCommand && settingsManager.pushToTalkMode == .rightCommand {
                                settingsManager.pushToTalkMode = .fn
                            }
                            // Notify app to update monitors
                            NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                        }
                    ),
                    standalone: false
                )

                // Show configuration options when enabled
                if settingsManager.pushToTalkMode != .disabled {
                    Divider()

                    // Push-to-talk key selection row
                    SettingsShortcutRow(
                        systemImage: "keyboard",
                        title: "settings.shortcuts.pushToTalk.mode.title",
                        standalone: false
                    ) {
                        Picker(selection: Binding(
                            get: { settingsManager.pushToTalkMode },
                            set: { newValue in
                                settingsManager.pushToTalkMode = newValue
                                NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                            }
                        )) {
                            ForEach(PushToTalkMode.allCases.filter { $0 != .disabled }, id: \.self) { mode in
                                Text(mode.localizedName).tag(mode)
                                    .disabled(mode == .rightCommand && toggleUsesRightCommand)
                            }
                        } label: {
                            EmptyView()
                        }
                        .labelsHidden()
                        .pickerStyle(.menu)
                        .frame(width: 180)
                    }

                    // Double press to lock toggle - only show for single bare modifier modes
                    // Custom shortcuts use their own hold/release behavior via KeyboardShortcuts
                    // Combo modes (FN+Control, FN+Option) don't support double-press-to-lock
                    if settingsManager.pushToTalkMode != .custom
                        && settingsManager.pushToTalkMode != .fnControl
                        && settingsManager.pushToTalkMode != .fnOption {
                        Divider()

                        SettingsToggleRow(
                            title: "settings.shortcuts.pushToTalk.doublePress.title",
                            info: "settings.shortcuts.pushToTalk.doublePress.subtitle",
                            isOn: $settingsManager.pushToTalkDoublePressEnabled,
                            standalone: false
                        )
                        // CRITICAL: Post notification when double-press setting changes
                        // Without this, BareModifierKeyMonitor.doublePressEnabled won't update until app restart
                        // because AudioRecordingManager.setupPushToTalk() only runs on .shortcutDidChange notifications
                        .onChange(of: settingsManager.pushToTalkDoublePressEnabled) { _, _ in
                            NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                        }
                    }

                    // Show custom shortcut recorder for custom mode
                    if settingsManager.pushToTalkMode == .custom {
                        Divider()

                        SettingsShortcutRow(
                            systemImage: "record.circle",
                            title: "settings.shortcuts.pushToTalk.custom.title",
                            standalone: false
                        ) {
                            KeyboardShortcuts.Recorder(for: .pushToTalk) { _ in
                                NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
                                AppLogger.ui.debug("⌨️ Push to Talk custom shortcut updated via settings")
                            }
                        }
                    }
                }
            }
        }
    }

    private var resetRow: some View {
        HStack {
            Button {
                showResetShortcutsConfirmation = true
            } label: {
                HStack(spacing: 6) {
                    Image(systemName: "arrow.counterclockwise")
                        .font(.system(size: 12))
                Text("settings.shortcuts.reset.button".localized)
                        .font(.system(size: 13))
                }
                .foregroundColor(.secondary)
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(Color.gray.opacity(0.1))
                .cornerRadius(6)
            }
            .buttonStyle(.plain)
            .confirmationDialog(
                "settings.shortcuts.reset.dialog.title",
                isPresented: $showResetShortcutsConfirmation,
                titleVisibility: .visible
            ) {
                Button(LocalizedStringKey("settings.shortcuts.reset.confirm"), role: .destructive) {
                    resetKeyboardShortcuts()
                }
                Button(LocalizedStringKey("common.cancel"), role: .cancel) { }
            } message: {
                Text("settings.shortcuts.reset.dialog.message".localized)
            }
            // Issue #1672: close the dialog before a page change removes this view.
            .closesPresentationsOnPageChange(
                isPresenting: showResetShortcutsConfirmation
            ) {
                showResetShortcutsConfirmation = false
            }

            Spacer()
        }
    }

    private func resetKeyboardShortcuts() {
        KeyboardShortcuts.reset([
            .toggleRecordingWithTranscription,
            .cancelRecording,
            .pushToTalk,
            .changeMode,
        ])

        AppLogger.ui.info("🔄 Keyboard shortcuts reset to defaults")
        NotificationCenter.default.post(name: .shortcutDidChange, object: nil)
    }
}
