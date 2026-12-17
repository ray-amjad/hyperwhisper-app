//
//  AutoDeleteSettingsManager.swift
//  hyperwhisper
//
//  AUTO-DELETE SETTINGS MANAGER
//  Manages settings for automatic deletion of old recordings and transcripts.
//
//  RESPONSIBILITIES:
//  - Store auto-delete enabled/disabled state
//  - Store time unit (minutes, hours, days)
//  - Store duration value (how many units before deletion)
//  - Persist settings via @AppStorage (UserDefaults)
//
//  ARCHITECTURE:
//  - Uses @AppStorage for automatic persistence
//  - Time unit is stored as raw string value for stability
//  - Default: OFF (recordings are kept indefinitely)
//
//  DELETION BEHAVIOR:
//  When enabled, transcripts older than the configured duration will be deleted
//  along with their associated audio files (both original and trimmed).
//

import Foundation
import SwiftUI
import os

// MARK: - Auto-Delete Time Unit

/// Represents the time unit for auto-delete duration
///
/// Cases:
/// - minutes: Delete recordings after X minutes
/// - hours: Delete recordings after X hours
/// - days: Delete recordings after X days
enum AutoDeleteTimeUnit: String, CaseIterable, Codable {
    case minutes
    case hours
    case days

    /// Localized display name for the time unit
    var localizedName: String {
        switch self {
        case .minutes:
            return NSLocalizedString("history.autoDelete.unit.minutes", value: "Minutes", comment: "")
        case .hours:
            return NSLocalizedString("history.autoDelete.unit.hours", value: "Hours", comment: "")
        case .days:
            return NSLocalizedString("history.autoDelete.unit.days", value: "Days", comment: "")
        }
    }

    /// The shared core's unit. The retention rule (#2077: 1 to 100 years per
    /// unit, nothing due below 1) is `hw_stats::retention`, pinned by
    /// `shared-conformance/history-retention-vectors.json`.
    var coreUnit: HwRetentionUnit {
        switch self {
        case .minutes:
            return .minutes
        case .hours:
            return .hours
        case .days:
            return .days
        }
    }

    /// The largest duration this unit accepts: 100 years (36,500 days).
    ///
    /// The Storage field accepts any whole number, and `Int` arithmetic on a
    /// huge one traps. The cleanup pass runs at launch, so one stored
    /// 999999999999999 crashed the app on every start (#2077). 100 years keeps
    /// every recording a real user has, and stays far below an overflow.
    var maximumValue: Int {
        Int(historyRetentionUnitMaximum(unit: coreUnit))
    }

    /// `value` brought into the range this unit accepts: 1 to `maximumValue`.
    func clampedValue(_ value: Int) -> Int {
        Int(historyRetentionClampValue(unit: coreUnit, value: Int64(value)))
    }

    /// Convert the value in this unit to seconds for date calculations
    ///
    /// Never traps: a value above `maximumValue` (one stored before #2077, or
    /// written into the defaults by hand) counts as `maximumValue`. A value
    /// below 1 is no retention at all, 0 seconds.
    /// - Parameter value: The number of units
    /// - Returns: The equivalent duration in seconds
    func toSeconds(_ value: Int) -> TimeInterval {
        let policy = HwRetentionPolicy(enabled: true, unit: coreUnit, value: Int64(value))
        return TimeInterval(historyRetentionSeconds(policy: policy) ?? 0)
    }
}

// MARK: - UserDefaults Keys

/// The `UserDefaults.standard` keys behind the auto-delete settings.
///
/// Shared by the `@AppStorage` properties below and by the plain `nonisolated`
/// readers the cleanup timer uses, so the two can never read different keys.
/// Deliberately not main-actor isolated.
enum AutoDeleteDefaultsKey {
    static let enabled = "autoDeleteEnabled"
    static let timeUnit = "autoDeleteTimeUnit"
    static let value = "autoDeleteValue"
}

// MARK: - Settings Snapshot

/// One read of every auto-delete setting, taken off the main actor for one
/// cleanup pass (HYPERWHISPER-Y0, #880). A plain value, so it can cross from the
/// background read queue to the main actor. It is never kept across passes.
struct AutoDeleteSettingsSnapshot: Sendable, Equatable {
    /// Whether auto-delete is on.
    let enabled: Bool
    /// The unit of `value`.
    let timeUnit: AutoDeleteTimeUnit
    /// How many units before a recording is deleted.
    let value: Int

    /// The cutoff for deletion: recordings older than this go.
    ///
    /// The same decisions the old main-actor `deletionCutoffDate` made: `nil`
    /// when auto-delete is off or the value is below 1, else `now` minus
    /// `value` units.
    func deletionCutoffDate(now: Date = Date()) -> Date? {
        // The shared core decides the span (nil when off or below 1); the
        // subtraction stays on `Date` so the cutoff is exactly `now` minus it.
        let policy = HwRetentionPolicy(enabled: enabled, unit: timeUnit.coreUnit, value: Int64(value))
        guard let secondsAgo = historyRetentionSeconds(policy: policy) else { return nil }
        return now.addingTimeInterval(-TimeInterval(secondsAgo))
    }
}

// MARK: - Auto-Delete Settings Manager

/// Manages automatic deletion settings for recordings and transcripts
///
/// SETTINGS STORED:
/// - autoDeleteEnabled: Whether auto-delete is active (default: false)
/// - autoDeleteTimeUnit: The unit of time (minutes, hours, days) - default: days
/// - autoDeleteValue: How many units before deletion (default: 30)
///
/// EXAMPLE CONFIGURATIONS:
/// - Delete after 30 days: enabled=true, unit=days, value=30
/// - Delete after 24 hours: enabled=true, unit=hours, value=24
/// - Delete after 60 minutes: enabled=true, unit=minutes, value=60
@MainActor
class AutoDeleteSettingsManager: ObservableObject {

    // MARK: - Logger

    /// Logger for auto-delete settings operations
    private let logger = Logger(subsystem: "com.hyperwhisper.app", category: "AutoDeleteSettings")

    // MARK: - Cleanup Service Reference

    /// Reference to the cleanup service for accessing next run time
    /// Set by hyperwhisperApp after initializing the cleanup service
    /// Weak to avoid retain cycle (cleanup service holds reference to this manager)
    weak var cleanupService: AutoDeleteCleanupService?

    // MARK: - Stored Settings

    // NOTE ON @AppStorage AND ObservableObject:
    // @AppStorage does NOT automatically trigger objectWillChange.send() like @Published does.
    // To ensure SwiftUI views properly update when these values change, we wrap @AppStorage
    // properties in computed properties that explicitly call objectWillChange.send().
    // Without this, toggling autoDeleteEnabled or changing autoDeleteValue would NOT
    // trigger UI updates in observers (e.g., the modal's conditional sections or HistoryView's icon).

    /// Private storage for auto-delete enabled state
    /// Exposed via computed property to ensure SwiftUI observer updates
    @AppStorage(AutoDeleteDefaultsKey.enabled) private var autoDeleteEnabledStorage: Bool = false

    /// Whether automatic deletion of old recordings is enabled
    /// Default: false (recordings are kept indefinitely)
    ///
    /// IMPORTANT: This computed property wraps @AppStorage to ensure objectWillChange is called,
    /// which triggers SwiftUI view updates. Direct @AppStorage doesn't integrate with ObservableObject.
    var autoDeleteEnabled: Bool {
        get { autoDeleteEnabledStorage }
        set {
            if autoDeleteEnabledStorage != newValue {
                objectWillChange.send()
                autoDeleteEnabledStorage = newValue
            }
        }
    }

    /// The time unit for auto-delete duration
    /// Stored as raw string value for stability across app versions
    /// Default: days
    @AppStorage(AutoDeleteDefaultsKey.timeUnit) private var autoDeleteTimeUnitRaw: String = AutoDeleteTimeUnit.days.rawValue

    /// Private storage for auto-delete value
    /// Exposed via computed property to ensure SwiftUI observer updates
    @AppStorage(AutoDeleteDefaultsKey.value) private var autoDeleteValueStorage: Int = 30

    /// The number of time units before a recording is deleted
    /// Must be a positive integer (minimum 1, at most the unit's `maximumValue`)
    /// Default: 30 (when combined with days unit = 30 days)
    ///
    /// IMPORTANT: This computed property wraps @AppStorage to ensure objectWillChange is called,
    /// which triggers SwiftUI view updates. Direct @AppStorage doesn't integrate with ObservableObject.
    var autoDeleteValue: Int {
        get { autoDeleteValueStorage }
        set {
            let clamped = autoDeleteTimeUnit.clampedValue(newValue)
            if autoDeleteValueStorage != clamped {
                objectWillChange.send()
                autoDeleteValueStorage = clamped
            }
        }
    }

    // MARK: - Computed Properties

    /// The time unit for auto-delete duration
    /// Provides type-safe access to the stored raw value
    ///
    /// IMPORTANT: Calls objectWillChange.send() to ensure SwiftUI observers update.
    var autoDeleteTimeUnit: AutoDeleteTimeUnit {
        get {
            AutoDeleteTimeUnit(rawValue: autoDeleteTimeUnitRaw) ?? .days
        }
        set {
            if autoDeleteTimeUnitRaw != newValue.rawValue {
                objectWillChange.send()
                autoDeleteTimeUnitRaw = newValue.rawValue
                // 60,000,000 minutes is in range; 60,000,000 days is not (#2077).
                if autoDeleteValueStorage > newValue.maximumValue {
                    autoDeleteValueStorage = newValue.maximumValue
                }
            }
        }
    }

    // MARK: - Off-Main-Actor Reads (HYPERWHISPER-Y0, #880)

    // The cleanup timer must not read these settings through @AppStorage on the
    // main actor: that getter enters SwiftUI's UserDefaultLocation and then a
    // synchronous cfprefsd round trip, and a slow cfprefsd froze the app there
    // once a minute. These readers go straight to UserDefaults, hold no
    // main-actor state, and are called from a background queue. They read the
    // live value on every call (nothing is cached), so a toggle in Settings is
    // seen by the very next tick. The @AppStorage properties above stay for the
    // views, which need their objectWillChange.
    //
    // There is deliberately no main-actor `deletionCutoffDate` any more: the
    // timer was its only caller, and its three @AppStorage reads kept the
    // enabled path freezing. The cutoff now comes from
    // `AutoDeleteSettingsSnapshot.deletionCutoffDate(now:)`.

    /// Reads the auto-delete flag exactly as `@AppStorage(AutoDeleteDefaultsKey.enabled)`
    /// with a default of `false` does: a stored Bool, else the default.
    nonisolated static func isAutoDeleteEnabled(in defaults: UserDefaults) -> Bool {
        (defaults.object(forKey: AutoDeleteDefaultsKey.enabled) as? Bool) ?? false
    }

    /// Reads the time unit exactly as `autoDeleteTimeUnit`'s getter does: the
    /// stored raw String (default `days`), and `.days` for an unknown raw value.
    nonisolated static func autoDeleteTimeUnit(in defaults: UserDefaults) -> AutoDeleteTimeUnit {
        let raw = (defaults.object(forKey: AutoDeleteDefaultsKey.timeUnit) as? String)
            ?? AutoDeleteTimeUnit.days.rawValue
        return AutoDeleteTimeUnit(rawValue: raw) ?? .days
    }

    /// Reads the duration value exactly as `@AppStorage(AutoDeleteDefaultsKey.value)`
    /// with a default of `30` does: a stored Int, else the default. No clamp
    /// here, as in the getter; the snapshot's cutoff rejects a value below 1.
    nonisolated static func autoDeleteValue(in defaults: UserDefaults) -> Int {
        (defaults.object(forKey: AutoDeleteDefaultsKey.value) as? Int) ?? 30
    }

    /// Every setting the cleanup timer needs, read together from `defaults`.
    nonisolated static func settingsSnapshot(in defaults: UserDefaults) -> AutoDeleteSettingsSnapshot {
        AutoDeleteSettingsSnapshot(
            enabled: isAutoDeleteEnabled(in: defaults),
            timeUnit: autoDeleteTimeUnit(in: defaults),
            value: autoDeleteValue(in: defaults)
        )
    }

    /// The live settings from `UserDefaults.standard`, the store the
    /// `@AppStorage` properties use. Safe to call off the main actor, and the
    /// only settings read the cleanup timer makes. A test double overrides it,
    /// because tests must never read or write the host app's real defaults.
    nonisolated func settingsSnapshotFromDefaults() -> AutoDeleteSettingsSnapshot {
        Self.settingsSnapshot(in: .standard)
    }

    // MARK: - Initialization

    init() {
        // Validate stored value is positive
        if autoDeleteValue < 1 {
            autoDeleteValue = 30
            logger.warning("Auto-delete value was invalid, reset to 30")
        } else if autoDeleteValue > autoDeleteTimeUnit.maximumValue {
            // A value stored before #2077 capped it.
            autoDeleteValue = autoDeleteTimeUnit.maximumValue
            logger.warning("Auto-delete value was above the maximum, clamped to \(self.autoDeleteValue, privacy: .public)")
        }
    }

    // MARK: - Public Methods

    /// Validates and sets the auto-delete value
    /// Ensures the value is at least 1 and at most the unit's `maximumValue`
    ///
    /// - Parameter value: The new value to set
    func setAutoDeleteValue(_ value: Int) {
        autoDeleteValue = value
        logger.info("Auto-delete value set to \(self.autoDeleteValue, privacy: .public) \(self.autoDeleteTimeUnit.rawValue, privacy: .public)")
    }

}
