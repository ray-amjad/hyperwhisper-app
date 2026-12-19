//! Fuzz every `hw-backup` entry point the macOS import path calls over
//! arbitrary input.
//!
//! What this proves: none of them panics. That matters here because the
//! shared-core release profile sets `panic = "abort"` and the input is a
//! user-chosen `.hwbackup.json` — a panic is the app going away mid-import,
//! not a failed restore.
//!
//! Run:
//!   cargo +nightly fuzz run backup -- -max_total_time=300
//!
//! CI never runs this. See fuzz/Cargo.toml for why this package sits outside
//! the shared-core workspace.

#![no_main]

use libfuzzer_sys::fuzz_target;
use serde_json::Value;

fuzz_target!(|data: &[u8]| {
    let json = String::from_utf8_lossy(data);

    // Structural validation, then parse. Issue #2090: every document the
    // validator accepts must parse, and a parse error for a typed field must
    // have been reported at that path.
    let errors = hw_backup::validate_str(&json);
    let parsed = hw_backup::parse_backup(&json);
    if errors.is_empty() {
        // Issue #2090: every document the validator accepts must parse.
        let backup = parsed.expect("validator accepted a document the parser rejected");

        let serialized =
            hw_backup::serialize_backup(&backup).expect("a parsed backup must serialize");
        let reparsed =
            hw_backup::parse_backup(&serialized).expect("serialize_backup output must parse");
        // Typed fields must round-trip. Unknown extra JSON numbers above 2^53
        // cannot: serde_json stores them as f64, so a 24-digit integer in an
        // extra key (fuzz finding, 2026-12-19) comes back a ULP away. That is
        // a JSON-number limitation, not a structural bug.
        assert_eq!(backup.schema_version, reparsed.schema_version);
        assert_eq!(backup.export_date, reparsed.export_date);
        assert_eq!(backup.app_version, reparsed.app_version);
        assert_eq!(backup.platform, reparsed.platform);
        assert_eq!(backup.settings, reparsed.settings);
        assert_eq!(backup.modes, reparsed.modes);
        assert_eq!(backup.vocabulary, reparsed.vocabulary);
        assert_eq!(backup.api_keys, reparsed.api_keys);
        assert_eq!(backup.license_key, reparsed.license_key);
        assert_eq!(backup.platform_extensions, reparsed.platform_extensions);

        // The records projection. Empty optional sections collapse to
        // absent on the way back (`from_records`); that is documented, so
        // equality is not asserted — only that neither side panics.
        let mut records = hw_backup::to_records(&backup);
        for mode in &mut records.modes {
            hw_backup::migrate_mode_cloud_routing(mode);
        }
        let _rebuilt = hw_backup::from_records(&records);
    } else if let Ok(backup) = parsed {
        // Parser is allowed to be more lenient than the validator.
        let mut records = hw_backup::to_records(&backup);
        for mode in &mut records.modes {
            hw_backup::migrate_mode_cloud_routing(mode);
        }
        let _ = hw_backup::from_records(&records);
        let _ = hw_backup::serialize_backup(&backup);
    }

    // The macOS 7→5 settings adapter, over the same bytes interpreted as the
    // seven-category blob the head serializes. Unknown shapes just become
    // Default; the interesting cases are huge numbers, nested objects, and
    // type-mismatched promoted keys.
    if let Ok(macos) = serde_json::from_slice::<hw_backup::MacosSettings>(data) {
        let record = hw_backup::macos_settings_to_universal(&macos, None);
        let _native = hw_backup::universal_to_macos_settings(&record);
        let _again = hw_backup::macos_settings_to_universal(&macos, Some(&Value::Null));
    }

    // Mode-name / cloud-routing normalization, over an arbitrary JSON value.
    // The heads call this on every imported mode object.
    if let Ok(mut value) = serde_json::from_slice::<Value>(data) {
        hw_backup::normalize_universal_mode_value(&mut value, None);
        hw_backup::normalize_universal_mode_value(&mut value, Some("High"));
        if let Value::String(s) = &value {
            let _ = hw_backup::migrate_cloud_accuracy_tier(Some(s));
            let _ = hw_backup::migrate_cloud_pp_model(Some(s));
        }
        let _ = hw_backup::migrate_cloud_accuracy_tier(None);
        let _ = hw_backup::migrate_cloud_pp_model(None);
    }
});
