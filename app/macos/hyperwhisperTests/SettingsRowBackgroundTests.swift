//
//  SettingsRowBackgroundTests.swift
//  hyperwhisperTests
//

import Testing

struct SettingsRowBackgroundTests {
    @Test func standaloneRowsShareOneCardStyle() throws {
        let views = "app/macos/hyperwhisper/Views/"
        for row in ["SettingsToggleRow", "SettingsPickerRow", "SettingsActionRow", "SettingsShortcutRow"] {
            let body = try ProductionSource.slice(
                of: views + "Components/SettingsComponents.swift",
                from: "struct \(row)", to: "\n}"
            )
            #expect(body.contains(".applyConditionalBackground(standalone: standalone)"), "\(row)")
            #expect(!body.contains("if standalone"), "\(row)")
        }
        let card = try ProductionSource.slice(
            of: views + "Settings/SettingsSharedStyles.swift",
            from: "struct ConditionalBackgroundModifier:", to: "extension View"
        )
        #expect(card.contains("cornerRadius: DesignConstants.CornerRadius.medium"))
        #expect(card.contains(".fill(.thinMaterial)"))
        #expect(card.contains(".stroke(Color(nsColor: .separatorColor), lineWidth: 1)"))
    }
}
