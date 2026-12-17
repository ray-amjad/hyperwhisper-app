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
    /// Single-colour marks sit on a dark rounded tile in white (the mock-up's
    /// Grok tile, the .NET heads' neutral chip), so a white or a thin mark
    /// reads on a light bar and a dark one alike.
    static let tileColor = Color(red: 0x1F / 255, green: 0x20 / 255, blue: 0x24 / 255)
    static let tileCornerRatio: CGFloat = 0.25
    static let tileInsetRatio: CGFloat = 0.14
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

    var body: some View {
        logo
            .frame(width: size, height: size)
            .overlay(alignment: .bottomTrailing) {
                badge.offset(x: TranscriptionLabelMetrics.badgeOverhang, y: TranscriptionLabelMetrics.badgeOverhang)
            }
            .padding(.trailing, TranscriptionLabelMetrics.badgeOverhang)
    }

    /// Multicolour marks (Gemini, Google, Cohere) draw as they are. Every
    /// other mark, and the monogram, is white on the dark tile: several marks
    /// ship as white glyphs (Grok, OpenAI, ...) and a template tinted with the
    /// surrounding style came out faint in the light status bar and History.
    @ViewBuilder
    private var logo: some View {
        if let asset = label.logoAssetName, label.logoIsMulticolor {
            Image(asset)
                .renderingMode(.original)
                .resizable()
                .aspectRatio(contentMode: .fit)
        } else {
            RoundedRectangle(cornerRadius: size * TranscriptionLabelMetrics.tileCornerRatio, style: .continuous)
                .fill(TranscriptionLabelMetrics.tileColor)
                .overlay {
                    if let asset = label.logoAssetName {
                        Image(asset)
                            .renderingMode(.template)
                            .resizable()
                            .aspectRatio(contentMode: .fit)
                            .foregroundStyle(Color.white)
                            .padding(size * TranscriptionLabelMetrics.tileInsetRatio)
                    } else {
                        Text(label.monogram)
                            .font(.system(size: size * 0.6, weight: .bold))
                            .foregroundStyle(Color.white)
                    }
                }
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
            .fontWeight(.bold)
            .symbolRenderingMode(.monochrome)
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
    /// glyph always sits on the white disc, in light and dark mode. The key's
    /// grey is #48484E, 9:1 against the white disc, and the thin key glyph is
    /// drawn bold so it does not wash out at 8 pt (Mac verify).
    static func color(for route: TranscriptionRoute) -> Color {
        switch route {
        case .hyperwhisperCloud: return Color(red: 0x0A / 255, green: 0x6C / 255, blue: 0xFF / 255)
        case .ownKey: return Color(red: 0x48 / 255, green: 0x48 / 255, blue: 0x4E / 255)
        case .onDevice: return Color(red: 0x1F / 255, green: 0x9D / 255, blue: 0x45 / 255)
        }
    }
}

/// The logo + badge rendered to an image, for NSMenu items.
@MainActor
enum TranscriptionLabelImage {
    static func render(_ label: TranscriptionLabel, size: CGFloat = TranscriptionLabelMetrics.inlineLogo) -> NSImage? {
        let renderer = ImageRenderer(
            content: TranscriptionLogoBadge(label: label, size: size)
                .padding(.bottom, TranscriptionLabelMetrics.badgeOverhang)
        )
        renderer.scale = NSScreen.main?.backingScaleFactor ?? 2
        return renderer.nsImage
    }
}
