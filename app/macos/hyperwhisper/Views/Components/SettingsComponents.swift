//
//  SettingsComponents.swift
//  hyperwhisper
//
//  SHARED SETTINGS COMPONENTS
//  Reusable UI components for settings views to ensure consistency.
//  All settings-related views should use these components.
//
//  COMPONENTS:
//  - SettingsToggleRow: Toggle switch with title, subtitle, and info
//  - SettingsActionRow: Action button with title, subtitle and info
//  - SettingsShortcutRow: Keyboard shortcut row (recorder or key picker)
//  - InfoTooltipButton: Information button with popover
//  - SettingsInfoSlot: The (i) button, or the same width left empty

import SwiftUI
import KeyboardShortcuts

// MARK: - Settings Row Link

/// The title-line link of a settings row: where it goes, and the words that
/// name it.
///
/// One value rather than two optionals, because a destination without a label
/// renders a glyph with an empty tooltip and an unnamed VoiceOver link —
/// `.help()` sets the accessibility *hint*, not the label, so a glyph-only
/// control needs both. Supplying half of that must not compile.
struct SettingsRowLink {
    let url: URL
    let label: LocalizedStringKey
}

// MARK: - Settings Toggle Row

/// A standardized toggle row for settings
/// Used throughout settings views for boolean preferences
///
/// `titleLink` hangs a small "open in browser" glyph next to the title, for a
/// setting whose pay-off is a web page — the page stays reachable whether or
/// not the toggle is on. It defaults to nothing, so rows that do not want one
/// are unaffected.
struct SettingsToggleRow: View {
    let title: LocalizedStringKey
    var subtitle: LocalizedStringKey?
    var info: LocalizedStringKey?
    @Binding var isOn: Bool
    var standalone: Bool = true
    var titleFont: Font = .headline
    var subtitleFont: Font = .caption
    var titleLink: SettingsRowLink?

    /// The title-line link, or nothing at all.
    @ViewBuilder
    private var titleLinkGlyph: some View {
        if let titleLink {
            Link(destination: titleLink.url) {
                Image(systemName: "arrow.up.forward.app")
            }
            .buttonStyle(.plain)
            .foregroundColor(.accentColor)
            .help(titleLink.label)
            .accessibilityLabel(Text(titleLink.label))
        }
    }

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(title)
                        .font(titleFont)
                    titleLinkGlyph
                }
                if let subtitle {
                    Text(subtitle)
                        .font(subtitleFont)
                        .foregroundColor(.secondary)
                }
            }

            Spacer(minLength: 12)
            Toggle("", isOn: $isOn)
                .toggleStyle(.switch)
                .tint(.blue)
                .labelsHidden()
            
            SettingsInfoSlot(info: info)
        }
        .padding(SettingsLayout.rowPadding)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .fill(.thinMaterial)
                } else {
                    Color.clear
                }
            }
        )
        .overlay(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .stroke(Color(nsColor: .separatorColor), lineWidth: 1)
                } else {
                    EmptyView()
                }
            }
        )
    }
}

// MARK: - Settings Picker Row

/// A standardized picker row for settings
/// Used throughout settings views for enum/dropdown preferences
/// Matches the style of SettingsToggleRow but with a dropdown menu
struct SettingsPickerRow<T: Hashable>: View {
    let title: LocalizedStringKey
    var subtitle: LocalizedStringKey?
    var info: LocalizedStringKey?
    @Binding var selection: T
    let options: [T]
    let optionLabel: (T) -> String
    var standalone: Bool = true
    var pickerWidth: CGFloat = 140

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.headline)
                if let subtitle {
                    Text(subtitle)
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
            }

            Spacer(minLength: 12)

            Picker("", selection: $selection) {
                ForEach(options, id: \.self) { option in
                    Text(optionLabel(option)).tag(option)
                }
            }
            .labelsHidden()
            .pickerStyle(.menu)
            .frame(width: pickerWidth)

            SettingsInfoSlot(info: info)
        }
        .padding(SettingsLayout.rowPadding)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .fill(.thinMaterial)
                } else {
                    Color.clear
                }
            }
        )
        .overlay(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .stroke(Color(nsColor: .separatorColor), lineWidth: 1)
                } else {
                    EmptyView()
                }
            }
        )
    }
}

// MARK: - Settings Action Row

/// A standardized action row for settings
/// Used for rows that trigger an action when clicked
struct SettingsActionRow: View {
    let title: LocalizedStringKey
    var subtitle: LocalizedStringKey?
    var info: LocalizedStringKey?
    let buttonTitle: LocalizedStringKey
    var isDisabled: Bool = false
    var standalone: Bool = true
    let action: () -> Void
    
    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.headline)
                if let subtitle {
                    Text(subtitle)
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
            }
            
            Spacer(minLength: 12)
            
            Button(buttonTitle, action: action)
                .buttonStyle(.borderedProminent)
                .controlSize(.regular)
                .disabled(isDisabled)

            SettingsInfoSlot(info: info)
        }
        .padding(SettingsLayout.rowPadding)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .fill(.thinMaterial)
                } else {
                    Color.clear
                }
            }
        )
        .overlay(
            Group {
                if standalone {
                    RoundedRectangle(cornerRadius: DesignConstants.CornerRadius.medium, style: .continuous)
                        .stroke(Color(nsColor: .separatorColor), lineWidth: 1)
                } else {
                    EmptyView()
                }
            }
        )
    }
}

// MARK: - Settings Shortcut Row

/// A standardized keyboard shortcut row for settings: icon, title, an optional
/// subtitle, and a trailing control (a shortcut recorder, or a picker for a
/// key choice). The `recorder:` initializer covers the plain case.
struct SettingsShortcutRow<Control: View>: View {
    let systemImage: String
    let title: LocalizedStringKey
    var subtitle: LocalizedStringKey?
    var standalone: Bool = true
    let control: () -> Control

    init(
        systemImage: String,
        title: LocalizedStringKey,
        subtitle: LocalizedStringKey? = nil,
        standalone: Bool = true,
        @ViewBuilder control: @escaping () -> Control
    ) {
        self.systemImage = systemImage
        self.title = title
        self.subtitle = subtitle
        self.standalone = standalone
        self.control = control
    }

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            Image(systemName: systemImage)
                .font(.title2)
                .foregroundColor(.accentColor)
                .frame(width: 30)

            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.headline)
                if let subtitle {
                    Text(subtitle)
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
            }

            Spacer(minLength: 12)

            control()

            SettingsInfoSlot(info: nil)
        }
        .padding(SettingsLayout.rowPadding)
        .frame(maxWidth: .infinity, alignment: .leading)
        .applyConditionalBackground(standalone: standalone)
    }
}

extension SettingsShortcutRow where Control == AnyView {
    /// A row whose control is the plain recorder for `recorder`.
    init(
        systemImage: String,
        title: LocalizedStringKey,
        subtitle: LocalizedStringKey? = nil,
        standalone: Bool = true,
        recorder: KeyboardShortcuts.Name
    ) {
        self.init(systemImage: systemImage, title: title, subtitle: subtitle, standalone: standalone) {
            AnyView(
                KeyboardShortcuts.Recorder(for: recorder)
                    .environment(\.controlSize, .regular)
            )
        }
    }
}

// MARK: - Settings Info Slot

/// The trailing (i) of a settings row, or an empty space of the same width
/// when the row has no info. Every row reserves it, so the toggles, pickers and
/// buttons of a card line up whether or not their row has an (i).
struct SettingsInfoSlot: View {
    let info: LocalizedStringKey?

    /// Wide enough for the caption-sized `info.circle` glyph.
    static let width: CGFloat = 16

    var body: some View {
        Group {
            if let info {
                InfoTooltipButton(text: info)
            } else {
                Color.clear
                    .accessibilityHidden(true)
            }
        }
        .frame(width: Self.width, height: Self.width)
    }
}

// MARK: - Info Tooltip Button

/// A small info button that shows a popover with help text
/// The popover supports multi-line text and will wrap at 300pt width
struct InfoTooltipButton: View {
    let text: LocalizedStringKey
    @State private var showingInfo = false

    var body: some View {
        Button(action: { showingInfo.toggle() }) {
            Image(systemName: "info.circle")
                .foregroundColor(.secondary)
                .font(.caption)
        }
        .buttonStyle(.plain)
        .popover(isPresented: $showingInfo, arrowEdge: .trailing) {
            VStack(alignment: .leading, spacing: 8) {
                Text(text)
                    .font(.caption)
                    .foregroundColor(.primary)
                    .lineSpacing(2)
                    .multilineTextAlignment(.leading)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(12)
            .frame(width: 300, alignment: .leading)
        }
    }
}

