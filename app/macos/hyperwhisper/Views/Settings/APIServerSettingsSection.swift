//
//  APIServerSettingsSection.swift
//  hyperwhisper
//
//  Settings → Local API. Toggle on to start a localhost-only
//  HTTP server that exposes /health, /models, /modes, /transcribe,
//  /post-process, /recordings/search so MCP clients, benchmarking scripts,
//  and Shortcuts/Raycast can drive HyperWhisper.
//

import SwiftUI
import AppKit

struct APIServerSettingsSection: View {
    @AppStorage(LocalAPIServerEnabledKey) private var enabled: Bool = false
    @ObservedObject private var server = LocalAPIServer.shared

    @State private var revealToken: Bool = false
    @State private var selectedTab: Tab = .connection

    private static let docsURL = URL(string: "https://hyperwhisper.com/docs/api-reference/local-api/overview")!
    private static let mcpDocsURL = URL(string: "https://hyperwhisper.com/docs/api-reference/local-api/mcp-setup")!

    enum Tab: String, CaseIterable, Identifiable {
        case connection
        case mcp
        case curl

        var id: String { rawValue }
        var label: String {
            switch self {
            case .connection: return "settings.api_server.tab.connection".localized
            case .mcp: return "settings.api_server.tab.mcp".localized
            // A tool's name, the same in every language.
            case .curl: return "cURL"
            }
        }
    }

    var body: some View {
        SettingsSection(title: "settings.section.localApi") {
            topBar
            if enabled {
                tabBar
                tabContent
            }
        }
    }

    // MARK: - Top compact bar

    private var topBar: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 0) {
                Text("settings.api_server.subtitle")
                    .font(.callout)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(SettingsLayout.rowPadding)

                Divider()

                HStack(spacing: 12) {
                    Toggle("", isOn: Binding(
                        get: { enabled },
                        set: { newValue in
                            enabled = newValue
                            if newValue {
                                LocalAPIServer.shared.start()
                            } else {
                                LocalAPIServer.shared.stop()
                            }
                        }
                    ))
                    .labelsHidden()
                    .toggleStyle(.switch)

                    VStack(alignment: .leading, spacing: 2) {
                        Text(statusRow.title)
                            .font(.system(size: 13, weight: .semibold))
                        Text(statusRow.detail)
                            .font(.caption)
                            .foregroundColor(.secondary)
                    }

                    Spacer(minLength: 8)

                    Button {
                        NSWorkspace.shared.open(Self.docsURL)
                    } label: {
                        Label("settings.api_server.docs", systemImage: "arrow.up.right.square")
                            .labelStyle(.titleAndIcon)
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                }
                .padding(SettingsLayout.rowPadding)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
    }

    private var statusRow: (title: String, detail: String) {
        Self.statusRow(
            enabled: enabled,
            isRunning: server.isRunning,
            listeningPort: server.listeningPort,
            closingPorts: server.closingPorts,
            tokenSuffix: String(server.bearerToken.suffix(4))
        )
    }

    /// The two lines beside the switch.
    ///
    /// Switched off, the row says "Stopping…" while any old server still holds
    /// its listening socket, and "Server disabled" only once none does (issue
    /// #1464): it never reports the server disabled while its port is bound.
    /// Pure and `nonisolated` so a test can hold it to that rule.
    nonisolated static func statusRow(
        enabled: Bool,
        isRunning: Bool,
        listeningPort: UInt16,
        closingPorts: [UInt16],
        tokenSuffix: String
    ) -> (title: String, detail: String) {
        if !enabled {
            if !closingPorts.isEmpty {
                let bound = closingPorts.filter { $0 > 0 }.sorted()
                let detail = bound.isEmpty ? "127.0.0.1" : bound.map { "127.0.0.1:\($0)" }.joined(separator: ", ")
                let title = NSLocalizedString(
                    "settings.api_server.status.stopping",
                    value: "Stopping…",
                    comment: "Local API status while the old server still holds its port"
                )
                return (title, detail)
            }
            return (
                NSLocalizedString("settings.api_server.status.disabled", value: "Server disabled", comment: "Local API status: switched off"),
                NSLocalizedString("settings.api_server.status.noSockets", value: "No network sockets bound.", comment: "Local API status detail: switched off")
            )
        }
        let enabledTitle = NSLocalizedString(
            "settings.api_server.status.enabled",
            value: "Server enabled",
            comment: "Local API status: switched on"
        )
        if isRunning {
            let portText = listeningPort > 0 ? "127.0.0.1:\(listeningPort)" : "127.0.0.1"
            let format = NSLocalizedString(
                "settings.api_server.status.listening",
                value: "%1$@ · token ••••%2$@",
                comment: "Local API status detail: address, then the token's last 4 characters"
            )
            return (enabledTitle, String(format: format, portText, tokenSuffix))
        }
        return (
            enabledTitle,
            NSLocalizedString("settings.api_server.status.starting", value: "Starting…", comment: "Local API status detail: starting")
        )
    }

    // MARK: - Tab bar (underline-style)

    private var tabBar: some View {
        HStack(spacing: 22) {
            ForEach(Tab.allCases) { tab in
                tabButton(tab)
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 4)
        .overlay(alignment: .bottom) {
            Rectangle()
                .fill(Color.secondary.opacity(0.18))
                .frame(height: 1)
        }
    }

    private func tabButton(_ tab: Tab) -> some View {
        let isActive = selectedTab == tab
        return Button {
            selectedTab = tab
        } label: {
            VStack(spacing: 6) {
                Text(tab.label)
                    .font(.system(size: 13, weight: isActive ? .semibold : .regular))
                    .foregroundColor(isActive ? .primary : .secondary)
                Rectangle()
                    .fill(isActive ? Color.accentColor : Color.clear)
                    .frame(height: 2)
            }
            .padding(.top, 2)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    // MARK: - Tab content

    @ViewBuilder
    private var tabContent: some View {
        switch selectedTab {
        case .connection: connectionTab
        case .mcp: mcpTab
        case .curl: snippetTab(.curl)
        }
    }

    private var connectionTab: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 0) {
                kvRow(label: "settings.api_server.port".localized,
                      value: server.listeningPort > 0 ? "\(server.listeningPort)" : "—") {
                    Button("common.copy") { copyToPasteboard("\(server.listeningPort)") }
                        .buttonStyle(.bordered).controlSize(.small)
                        .disabled(server.listeningPort == 0)
                }
                Divider().padding(.vertical, 8)

                // #643: once revealed, the token wraps so all of it can be read.
                kvRow(label: "settings.api_server.token".localized,
                      value: tokenDisplay,
                      monospaced: true,
                      wrap: revealToken) {
                    HStack(spacing: 6) {
                        Button(LocalizedStringKey(revealToken ? "settings.api_server.token.hide" : "settings.api_server.token.reveal")) {
                            revealToken.toggle()
                        }
                            .buttonStyle(.bordered).controlSize(.small)
                            .disabled(server.bearerToken.isEmpty)
                        Button("common.copy") { copyToPasteboard(server.bearerToken) }
                            .buttonStyle(.bordered).controlSize(.small)
                            .disabled(server.bearerToken.isEmpty)
                        Button(role: .destructive) {
                            LocalAPIServer.shared.regenerateBearerToken()
                        } label: {
                            Image(systemName: "arrow.triangle.2.circlepath")
                        }
                        .buttonStyle(.bordered).controlSize(.small)
                        .help(LocalizedStringKey("settings.api_server.token.regenerate"))
                    }
                }

                Divider().padding(.vertical, 8)

                kvRow(label: "settings.api_server.portFile".localized,
                      value: LocalAPIServer.portFileURL.path,
                      monospaced: true,
                      truncate: true) {
                    Button("settings.api_server.portFile.show") {
                        NSWorkspace.shared.activateFileViewerSelecting([LocalAPIServer.portFileURL])
                    }
                    .buttonStyle(.bordered).controlSize(.small)
                }

                if let error = server.lastError {
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .foregroundColor(.orange)
                        Text(error)
                            .font(.caption)
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(.top, 8)
                }
            }
            .padding(SettingsLayout.rowPadding)
        }
    }

    private var mcpTab: some View {
        SettingsCard {
            VStack(alignment: .leading, spacing: 10) {
                Text("settings.api_server.mcp.hint")
                    .font(.caption)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)

                codeBlock(mcpSnippet)

                HStack {
                    Link(destination: Self.mcpDocsURL) {
                        Label("settings.api_server.mcp.guide", systemImage: "book")
                            .font(.caption)
                    }
                    Spacer()
                    Button("common.copy") { copyToPasteboard(mcpSnippet) }
                        .buttonStyle(.bordered).controlSize(.small)
                }
            }
            .padding(SettingsLayout.rowPadding)
        }
    }

    private func snippetTab(_ language: SnippetLanguage) -> some View {
        let snippet = snippet(for: language)
        return SettingsCard {
            VStack(alignment: .leading, spacing: 10) {
                Text("settings.api_server.curl.hint")
                    .font(.caption)
                    .foregroundColor(.secondary)

                codeBlock(snippet)

                HStack {
                    Spacer()
                    Button("common.copy") { copyToPasteboard(snippet) }
                        .buttonStyle(.bordered).controlSize(.small)
                }
            }
            .padding(SettingsLayout.rowPadding)
        }
    }

    // MARK: - Reusable bits

    private func kvRow<Trailing: View>(
        label: String,
        value: String,
        monospaced: Bool = false,
        truncate: Bool = false,
        wrap: Bool = false,
        @ViewBuilder trailing: () -> Trailing
    ) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            Text(label)
                .font(.caption)
                .foregroundColor(.secondary)
                .frame(width: 100, alignment: .leading)
            Group {
                if monospaced {
                    Text(value).font(.system(.caption, design: .monospaced))
                } else {
                    Text(value).font(.system(size: 13))
                }
            }
            .textSelection(.enabled)
            .lineLimit(wrap ? nil : 1)
            .truncationMode(truncate ? .middle : .tail)
            .fixedSize(horizontal: false, vertical: wrap)
            .frame(maxWidth: .infinity, alignment: .leading)
            trailing()
        }
    }

    private func codeBlock(_ text: String) -> some View {
        Text(text)
            .font(.system(.caption, design: .monospaced))
            .textSelection(.enabled)
            .padding(10)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(RoundedRectangle(cornerRadius: 6).fill(Color(nsColor: .textBackgroundColor).opacity(0.6)))
    }

    // MARK: - Snippets

    private enum SnippetLanguage {
        case curl
    }

    private func snippet(for language: SnippetLanguage) -> String {
        switch language {
        case .curl:
            return """
            PORT=\(server.listeningPort > 0 ? "\(server.listeningPort)" : "$(jq -r .port ~/Library/Application\\ Support/HyperWhisper/local-api.json)")
            TOKEN=\(server.bearerToken.isEmpty ? "$(jq -r .token ~/Library/Application\\ Support/HyperWhisper/local-api.json)" : server.bearerToken)
            curl -s http://127.0.0.1:$PORT/health | jq .
            curl -s -H "Authorization: Bearer $TOKEN" "http://127.0.0.1:$PORT/models" | jq .
            """
        }
    }

    // MARK: - Helpers

    private var tokenDisplay: String {
        if server.bearerToken.isEmpty { return "settings.api_server.token.none".localized }
        if revealToken { return server.bearerToken }
        let masked = String(repeating: "•", count: max(server.bearerToken.count - 4, 0))
        return masked + server.bearerToken.suffix(4)
    }

    private var mcpSnippet: String {
        """
        {
          "mcpServers": {
            "hyperwhisper": {
              "command": "npx",
              "args": ["-y", "@hyperwhisper/mcp"]
            }
          }
        }
        """
    }

    private func copyToPasteboard(_ text: String) {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(text, forType: .string)
    }
}
