//
//  TranscriptionLabelView.swift
//  hyperwhisper
//
//  Draws a `TranscriptionLabel` (option A): the maker's logo with a small
//  corner badge for where the model runs, then the model's name. The hover
//  text spells it out. Used by the mode card, the status bar and History; the
//  menu bar's mode list uses `TranscriptionLabelImage` because an NSMenu item
//  can only show an image and text.
//

import AppKit
import SwiftUI

struct TranscriptionLabelView: View {
    let label: TranscriptionLabel
    var fontSize: CGFloat = 11
    var showsName = true

    var body: some View {
        HStack(spacing: 4) {
            TranscriptionLogoBadge(label: label, size: fontSize + 4)
            if showsName {
                Text(label.modelName)
                    .font(.system(size: fontSize))
                    .lineLimit(1)
                    .truncationMode(.tail)
            }
        }
        .help(label.tooltip)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(label.tooltip)
    }
}

/// The logo with its route badge in the bottom-trailing corner.
struct TranscriptionLogoBadge: View {
    let label: TranscriptionLabel
    var size: CGFloat = 15
    /// The ink for single-colour (template) logos. `.primary` adapts to light
    /// and dark; the menu image passes a fixed grey because it is rendered once.
    var logoInk: Color = .primary

    var body: some View {
        logo
            .frame(width: size, height: size)
            .overlay(alignment: .bottomTrailing) {
                badge.offset(x: size * 0.28, y: size * 0.22)
            }
            .padding(.trailing, size * 0.25)
    }

    @ViewBuilder
    private var logo: some View {
        if let asset = label.logoAssetName {
            Image(asset)
                .renderingMode(label.logoIsMulticolor ? .original : .template)
                .resizable()
                .aspectRatio(contentMode: .fit)
                .foregroundStyle(logoInk)
        } else {
            Text(label.monogram)
                .font(.system(size: size * 0.6, weight: .bold))
                .foregroundStyle(logoInk)
                .frame(width: size, height: size)
                .background(Circle().fill(Color.secondary.opacity(0.2)))
        }
    }

    private var badge: some View {
        let diameter = size * 0.62
        return Image(systemName: Self.symbol(for: label.route))
            .font(.system(size: diameter * 0.6, weight: .bold))
            .foregroundStyle(.white)
            .frame(width: diameter, height: diameter)
            .background(Circle().fill(Self.color(for: label.route)))
            .overlay(Circle().stroke(Color(nsColor: .windowBackgroundColor), lineWidth: 1))
    }

    /// Cloud = HyperWhisper Cloud, key = your own API key, chip = on-device.
    static func symbol(for route: TranscriptionRoute) -> String {
        switch route {
        case .hyperwhisperCloud: return "cloud.fill"
        case .ownKey: return "key.fill"
        case .onDevice: return "cpu"
        }
    }

    /// Today's semantics: green on-device, blue cloud; own key is neutral.
    static func color(for route: TranscriptionRoute) -> Color {
        switch route {
        case .hyperwhisperCloud: return .blue
        case .ownKey: return .gray
        case .onDevice: return .green
        }
    }
}

/// The logo + badge rendered to an image, for NSMenu items.
@MainActor
enum TranscriptionLabelImage {
    static func render(_ label: TranscriptionLabel, size: CGFloat = 13) -> NSImage? {
        let renderer = ImageRenderer(
            content: TranscriptionLogoBadge(label: label, size: size, logoInk: Color(white: 0.5))
                .padding(.bottom, size * 0.25)
        )
        renderer.scale = NSScreen.main?.backingScaleFactor ?? 2
        return renderer.nsImage
    }
}
