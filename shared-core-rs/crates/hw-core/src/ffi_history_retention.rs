//! UniFFI surface for the history auto-delete policy (`hw_stats::retention`).
//!
//! Rust decides the cutoff; each head reads its own setting, passes `now` as
//! epoch seconds and runs its own delete query (`date < cutoff`). Pinned by
//! `shared-conformance/history-retention-vectors.json`.

use hw_stats::retention::{self, RetentionUnit};

/// The unit of the retention value. Mirrors `RetentionUnit`.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum HwRetentionUnit {
    Minutes,
    Hours,
    Days,
}

impl From<HwRetentionUnit> for RetentionUnit {
    fn from(u: HwRetentionUnit) -> Self {
        match u {
            HwRetentionUnit::Minutes => RetentionUnit::Minutes,
            HwRetentionUnit::Hours => RetentionUnit::Hours,
            HwRetentionUnit::Days => RetentionUnit::Days,
        }
    }
}

/// One read of the auto-delete setting.
#[derive(uniffi::Record, Clone, Copy, Debug, PartialEq, Eq)]
pub struct HwRetentionPolicy {
    /// Whether auto-delete is on.
    pub enabled: bool,
    /// The unit of `value`.
    pub unit: HwRetentionUnit,
    /// How many units a transcript is kept. Below 1 means no cleanup; above
    /// 100 years counts as 100 years.
    pub value: i64,
}

/// Seconds in one `unit`.
#[uniffi::export]
pub fn history_retention_unit_seconds(unit: HwRetentionUnit) -> i64 {
    retention::retention_unit_seconds(unit.into())
}

/// The largest value `unit` accepts: 100 years in that unit.
#[uniffi::export]
pub fn history_retention_unit_maximum(unit: HwRetentionUnit) -> i64 {
    retention::retention_unit_maximum(unit.into())
}

/// `value` brought into 1 ..= the unit's maximum.
#[uniffi::export]
pub fn history_retention_clamp_value(unit: HwRetentionUnit, value: i64) -> i64 {
    retention::retention_clamp_value(unit.into(), value)
}

/// How far back the cutoff lies, in seconds; `None` when nothing is ever due.
#[uniffi::export]
pub fn history_retention_seconds(policy: HwRetentionPolicy) -> Option<i64> {
    retention::retention_seconds(policy.enabled, policy.unit.into(), policy.value)
}

/// The cutoff as epoch seconds (a transcript created before it is due), or
/// `None` when nothing is due.
#[uniffi::export]
pub fn history_retention_cutoff(policy: HwRetentionPolicy, now_epoch_seconds: f64) -> Option<f64> {
    retention::retention_cutoff(policy.enabled, policy.unit.into(), policy.value, now_epoch_seconds)
}

/// Whether a transcript created at `created_at_epoch_seconds` is due under
/// `cutoff_epoch_seconds`. Strict: one exactly at the cutoff stays.
#[uniffi::export]
pub fn history_retention_is_due(created_at_epoch_seconds: f64, cutoff_epoch_seconds: f64) -> bool {
    retention::retention_is_due(created_at_epoch_seconds, cutoff_epoch_seconds)
}
