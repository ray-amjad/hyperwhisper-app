//
//  FormattingHelpers.swift
//  hyperwhisper
//
//  Shared human-readable formatting helpers used across views and flows.

import Foundation

/// Use the same unit on both sides of a provider limit. Even one byte over
/// must be visible when both values round to the same tenth of a MB or GB.
func formatFileSizeComparison(_ fileSize: Int64, limit: Int64) -> (String, String) {
    let useGB = limit >= 1024 * 1024 * 1024
    let unit: Int64 = useGB ? 1024 * 1024 * 1024 : 1024 * 1024
    func label(_ bytes: Int64) -> String {
        let amount = String(format: "%.1f", Double(bytes) / Double(unit))
        let number = amount.hasSuffix(".0") ? String(amount.dropLast(2)) : amount
        return number + (useGB ? " GB" : " MB")
    }

    let sizeLabel = label(fileSize)
    let limitLabel = label(limit)
    if fileSize > limit && sizeLabel == limitLabel {
        return ("\(fileSize) B", "\(limit) B")
    }
    return (sizeLabel, limitLabel)
}

/// Format a duration in seconds to a localized "minutes:seconds" string
func formatDuration(_ duration: TimeInterval) -> String {
    let minutes = Int(duration) / 60
    let seconds = Int(duration) % 60
    return "history.duration.format".localized(arguments: minutes, seconds)
}
