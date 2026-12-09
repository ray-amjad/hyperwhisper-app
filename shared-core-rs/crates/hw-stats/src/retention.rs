//! History auto-delete: which transcripts are due, given the retention setting
//! and `now` (#2077, #514). One copy for every head.
//!
//! The policy is "delete what is older than `value` units": a fixed span of
//! seconds back from `now`, no calendar, no start-of-day, no time zone. A row
//! exactly at the cutoff is kept (strict `<`). The head reads its own setting,
//! passes `now` as epoch seconds (Rust has no clock), and runs its own delete
//! query with the cutoff this returns.
//!
//! Where the three old copies disagreed (pinned by `decision` rows in
//! `shared-conformance/history-retention-vectors.json`):
//! - a value below 1 means no cleanup everywhere. The old Windows copy used a
//!   stored 0 as-is and deleted every transcript;
//! - a value above 100 years counts as 100 years (macOS, #2077). The .NET
//!   settings UIs stop at 365 days anyway.

/// The unit of the retention value. Windows and Linux only offer days.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum RetentionUnit {
    Minutes,
    Hours,
    Days,
}

/// The longest retention, in days: 100 years. Far below any overflow, and it
/// keeps every recording a real user has.
pub const RETENTION_MAX_DAYS: i64 = 36_500;

/// Seconds in one `unit`.
pub fn retention_unit_seconds(unit: RetentionUnit) -> i64 {
    match unit {
        RetentionUnit::Minutes => 60,
        RetentionUnit::Hours => 60 * 60,
        RetentionUnit::Days => 24 * 60 * 60,
    }
}

/// The largest value `unit` accepts: 100 years in that unit.
pub fn retention_unit_maximum(unit: RetentionUnit) -> i64 {
    match unit {
        RetentionUnit::Minutes => RETENTION_MAX_DAYS * 24 * 60,
        RetentionUnit::Hours => RETENTION_MAX_DAYS * 24,
        RetentionUnit::Days => RETENTION_MAX_DAYS,
    }
}

/// `value` brought into the range `unit` accepts: 1 to the unit's maximum.
pub fn retention_clamp_value(unit: RetentionUnit, value: i64) -> i64 {
    value.clamp(1, retention_unit_maximum(unit))
}

/// How far back the cutoff lies, in seconds, or `None` when nothing is ever
/// due: auto-delete is off, or the value is below 1. A value above the unit's
/// maximum counts as the maximum.
pub fn retention_seconds(enabled: bool, unit: RetentionUnit, value: i64) -> Option<i64> {
    if !enabled || value < 1 {
        return None;
    }
    Some(value.min(retention_unit_maximum(unit)) * retention_unit_seconds(unit))
}

/// The cutoff as epoch seconds: a transcript created before it is due.
/// `None` when nothing is due (see [`retention_seconds`]).
pub fn retention_cutoff(
    enabled: bool,
    unit: RetentionUnit,
    value: i64,
    now_epoch_seconds: f64,
) -> Option<f64> {
    retention_seconds(enabled, unit, value).map(|span| now_epoch_seconds - span as f64)
}

/// Whether a transcript created at `created_at_epoch_seconds` is due for
/// deletion under `cutoff`. Strict: a transcript exactly at the cutoff stays.
pub fn retention_is_due(created_at_epoch_seconds: f64, cutoff_epoch_seconds: f64) -> bool {
    created_at_epoch_seconds < cutoff_epoch_seconds
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hundred_years_in_every_unit() {
        for unit in [RetentionUnit::Minutes, RetentionUnit::Hours, RetentionUnit::Days] {
            let max = retention_unit_maximum(unit) * retention_unit_seconds(unit);
            assert_eq!(max, 36_500 * 86_400);
            assert_eq!(retention_seconds(true, unit, i64::MAX), Some(max));
        }
    }

    #[test]
    fn off_or_below_one_is_never_due() {
        assert_eq!(retention_seconds(false, RetentionUnit::Days, 30), None);
        assert_eq!(retention_seconds(true, RetentionUnit::Days, 0), None);
        assert_eq!(retention_seconds(true, RetentionUnit::Days, -5), None);
    }

    #[test]
    fn the_cutoff_itself_is_kept() {
        let cutoff = retention_cutoff(true, RetentionUnit::Hours, 2, 10_000.0).unwrap();
        assert_eq!(cutoff, 2_800.0);
        assert!(!retention_is_due(2_800.0, cutoff));
        assert!(retention_is_due(2_799.999, cutoff));
    }

    #[test]
    fn clamp_keeps_one_to_the_maximum() {
        assert_eq!(retention_clamp_value(RetentionUnit::Days, 0), 1);
        assert_eq!(retention_clamp_value(RetentionUnit::Days, 40_000), 36_500);
        assert_eq!(retention_clamp_value(RetentionUnit::Hours, 48), 48);
    }
}
