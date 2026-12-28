//! Conformance-vector tests for history auto-delete (retention):
//! `shared-conformance/history-retention-vectors.json`, driven through the
//! same functions the bindings export. macOS, shared-dotnet and Windows replay
//! the same file.

use std::path::PathBuf;

use hyperwhisper_core::ffi_history_retention::{
    history_retention_clamp_value, history_retention_cutoff, history_retention_is_due,
    history_retention_seconds, history_retention_unit_maximum, history_retention_unit_seconds,
    HwRetentionPolicy, HwRetentionUnit,
};
use serde_json::Value;

fn vectors() -> Value {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/history-retention-vectors.json");
    let json = std::fs::read_to_string(&path).expect("read history-retention-vectors.json");
    serde_json::from_str(&json).expect("parse history-retention-vectors.json")
}

fn unit(name: &str) -> HwRetentionUnit {
    match name {
        "minutes" => HwRetentionUnit::Minutes,
        "hours" => HwRetentionUnit::Hours,
        "days" => HwRetentionUnit::Days,
        other => panic!("unknown unit {other}"),
    }
}

#[test]
fn units_and_clamp() {
    let v = vectors();
    for name in ["minutes", "hours", "days"] {
        assert_eq!(history_retention_unit_seconds(unit(name)), v["unitSeconds"][name].as_i64().unwrap());
        assert_eq!(history_retention_unit_maximum(unit(name)), v["unitMaximum"][name].as_i64().unwrap());
    }
    for row in v["clamp"].as_array().unwrap() {
        assert_eq!(
            history_retention_clamp_value(unit(row["unit"].as_str().unwrap()), row["value"].as_i64().unwrap()),
            row["clamped"].as_i64().unwrap(),
            "{row}"
        );
    }
}

#[test]
fn policies() {
    let v = vectors();
    let rows = v["policies"].as_array().unwrap();
    assert!(rows.len() >= 12);
    let mut items = 0;
    for row in rows {
        let name = row["name"].as_str().unwrap();
        assert!(row["decision"].is_string(), "{name}: no decision");
        let p = &row["policy"];
        let policy = HwRetentionPolicy {
            enabled: p["enabled"].as_bool().unwrap(),
            unit: unit(p["unit"].as_str().unwrap()),
            value: p["value"].as_i64().unwrap(),
        };
        let now = row["now"].as_f64().unwrap();
        assert_eq!(history_retention_seconds(policy), row["retentionSeconds"].as_i64(), "{name}: seconds");
        let cutoff = history_retention_cutoff(policy, now);
        assert_eq!(cutoff, row["cutoff"].as_f64(), "{name}: cutoff");
        for item in row["items"].as_array().unwrap() {
            let created = item["createdAt"].as_f64().unwrap();
            let due = cutoff.is_some_and(|c| history_retention_is_due(created, c));
            assert_eq!(due, item["due"].as_bool().unwrap(), "{name}: item {created}");
            items += 1;
        }
    }
    assert!(items >= 30, "only {items} items");
}
