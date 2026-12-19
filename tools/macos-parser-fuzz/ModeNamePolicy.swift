// Vendored from app/macos/hyperwhisper/CoreData/PersistenceController+Models.swift
// for the standalone parser fuzzer. Keep in sync: ModeNamePolicy.

import Foundation

enum ModeNamePolicy {
    static func normalized(_ name: String) -> String? {
        let canonical = name.precomposedStringWithCanonicalMapping
        let characters = Array(canonical)
        guard let first = characters.firstIndex(where: hasMeaningfulScalar),
              let last = characters.lastIndex(where: hasMeaningfulScalar) else {
            return nil
        }

        return String(characters[first...last]).precomposedStringWithCanonicalMapping
    }

    static func storageName(_ proposed: String, replacing existing: String?) -> String {
        normalized(proposed) ?? existing.flatMap { normalized($0) } ?? "Untitled"
    }

    static func comparisonKey(_ name: String) -> String? {
        normalized(name)?.folding(
            options: [.caseInsensitive],
            locale: Locale(identifier: "en_US_POSIX")
        )
    }

    private static func hasMeaningfulScalar(_ character: Character) -> Bool {
        character.unicodeScalars.contains(where: isMeaningful)
    }

    private static func isMeaningful(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.properties.generalCategory {
        case .control, .format, .spaceSeparator, .lineSeparator, .paragraphSeparator,
             .nonspacingMark, .spacingMark, .enclosingMark, .unassigned:
            return false
        default:
            return true
        }
    }
}
