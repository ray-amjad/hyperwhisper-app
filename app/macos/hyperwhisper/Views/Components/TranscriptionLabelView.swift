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

/// The one set of logo and badge sizes (Ray's option A mock-up), the same
/// numbers as `TranscriptionLabelMetrics` in the shared .NET code that Windows
/// and Linux draw: a 16 pt logo on the mode card, 14 pt inline (status bar,
/// History, menu), and a 12 pt badge on the logo's bottom-right corner, a white
/// disc with the route glyph at 8 pt in the route colour, ringed in the window
/// colour so it stands off the logo.
enum TranscriptionLabelMetrics {
    static let cardLogo: CGFloat = 16
    static let inlineLogo: CGFloat = 14
    /// Outer diameter, ring included.
    static let badge: CGFloat = 12
    static let badgeRing: CGFloat = 1
    static let badgeGlyph: CGFloat = 8
    /// How far the badge sits past the logo's trailing and bottom edges.
    static let badgeOverhang: CGFloat = 4
}

struct TranscriptionLabelView: View {
    let label: TranscriptionLabel
    var fontSize: CGFloat = 11
    var showsName = true
    var logoSize: CGFloat = TranscriptionLabelMetrics.inlineLogo

    var body: some View {
        HStack(spacing: 4) {
            TranscriptionLogoBadge(label: label, size: logoSize)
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
    var size: CGFloat = TranscriptionLabelMetrics.inlineLogo
    /// The ink for single-colour (template) logos. `.primary` adapts to light
    /// and dark; the menu image passes a fixed grey because it is rendered once.
    var logoInk: Color = .primary

    var body: some View {
        logo
            .frame(width: size, height: size)
            .overlay(alignment: .bottomTrailing) {
                badge.offset(x: TranscriptionLabelMetrics.badgeOverhang, y: TranscriptionLabelMetrics.badgeOverhang)
            }
            .padding(.trailing, TranscriptionLabelMetrics.badgeOverhang)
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

    /// A white disc with the glyph in the route colour: a white glyph on a
    /// coloured 9 pt disc read as a plain coloured dot.
    private var badge: some View {
        let diameter = TranscriptionLabelMetrics.badge
        let ring = TranscriptionLabelMetrics.badgeRing
        return Image(systemName: Self.symbol(for: label.route))
            .resizable()
            .aspectRatio(contentMode: .fit)
            .foregroundStyle(Self.color(for: label.route))
            .frame(width: TranscriptionLabelMetrics.badgeGlyph, height: TranscriptionLabelMetrics.badgeGlyph)
            .frame(width: diameter, height: diameter)
            .background(Circle().fill(Color.white))
            .overlay(Circle().inset(by: ring / 2).stroke(Color(nsColor: .windowBackgroundColor), lineWidth: ring))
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
    /// Fixed tones (the mock-up's, same hex as the .NET heads) because the
    /// glyph always sits on the white disc, in light and dark mode.
    static func color(for route: TranscriptionRoute) -> Color {
        switch route {
        case .hyperwhisperCloud: return Color(red: 0x0A / 255, green: 0x6C / 255, blue: 0xFF / 255)
        case .ownKey: return Color(red: 0x5F / 255, green: 0x5F / 255, blue: 0x66 / 255)
        case .onDevice: return Color(red: 0x1F / 255, green: 0x9D / 255, blue: 0x45 / 255)
        }
    }
}

/// The logo + badge rendered to an image, for NSMenu items.
@MainActor
enum TranscriptionLabelImage {
    static func render(_ label: TranscriptionLabel, size: CGFloat = TranscriptionLabelMetrics.inlineLogo) -> NSImage? {
        let renderer = ImageRenderer(
            content: TranscriptionLogoBadge(label: label, size: size, logoInk: Color(white: 0.5))
                .padding(.bottom, TranscriptionLabelMetrics.badgeOverhang)
        )
        renderer.scale = NSScreen.main?.backingScaleFactor ?? 2
        return renderer.nsImage
    }
}
