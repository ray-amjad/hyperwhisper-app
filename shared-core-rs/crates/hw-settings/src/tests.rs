use super::*;
use std::collections::HashSet;

#[test]
fn keys_are_unique_and_native_keys_unique_per_platform() {
    let mut keys = HashSet::new();
    for s in REGISTRY {
        assert!(keys.insert(s.key), "duplicate key {}", s.key);
    }
    for p in Platform::ALL {
        let mut seen = HashSet::new();
        for s in REGISTRY {
            if let Some(n) = s.native_keys.on(p) {
                assert!(seen.insert(n), "{} native key {n} used twice", p.as_str());
            }
        }
    }
}

#[test]
fn every_row_is_well_formed() {
    for s in REGISTRY {
        assert!(!s.platforms().is_empty(), "{} exists nowhere", s.key);
        for p in Platform::ALL {
            assert_eq!(
                s.native_keys.on(p).is_some(),
                s.defaults.on(p).is_some(),
                "{}: a native key and a default go together on {}",
                s.key,
                p.as_str()
            );
            // Every default is a valid canonical value for the row.
            if let Some(d) = s.defaults.on(p) {
                if s.kind == SettingType::List {
                    assert_eq!(d, Default::Null, "{}", s.key);
                    continue;
                }
                let v = d.to_value();
                if v == Value::Null {
                    assert!(s.nullable, "{} defaults to null on {} but is not nullable", s.key, p.as_str());
                } else {
                    assert_eq!(validate(s.key, &v), Ok(v.clone()), "{} default on {}", s.key, p.as_str());
                    // and the platform can spell it
                    to_native(p, s.key, &v).unwrap_or_else(|e| panic!("{}: {e}", s.key));
                }
            }
        }
        assert_eq!(s.kind == SettingType::Enum, !s.allowed.is_empty(), "{}", s.key);
        // An enum value a platform offers is offered under a platform key.
        for a in s.allowed {
            for p in Platform::ALL {
                if a.on(p).is_some() {
                    assert!(s.native_keys.on(p).is_some(), "{} spells {} on {}", s.key, a.canonical, p.as_str());
                }
            }
        }
        if s.access != Access::Setting && s.access != Access::NotSettable {
            assert!(s.nullable, "{}: secrets and permissions carry no default value", s.key);
        }
    }
}

/// hw-backup maps the universal backup settings per platform. The registry must
/// say the same thing, not a second version of it.
#[test]
fn registry_agrees_with_hw_backup() {
    // hw-backup's Linux export writes null for these four when the store has
    // no value; the live Linux UI reads them with a real default.
    const BACKUP_NULL_DEFAULT: &[&str] = &[
        "streaming.provider",
        "streaming.language",
        "streaming.deepgramModel",
        "streaming.cloudTier",
    ];
    let overlap = backup_overlap();
    assert_eq!(overlap.len(), 24);
    for o in &overlap {
        let spec = REGISTRY
            .iter()
            .find(|s| s.backup == Some((o.category, o.key)))
            .unwrap_or_else(|| panic!("no registry row for backup {}.{}", o.category, o.key));
        assert_eq!(spec.key, format!("{}.{}", o.category, o.key));
        assert_eq!(spec.native_keys.linux, Some(o.linux_key), "{}", spec.key);
        assert_eq!(spec.native_keys.windows, o.windows_key, "{}", spec.key);
        if BACKUP_NULL_DEFAULT.contains(&spec.key) {
            assert_eq!(o.linux_backup_default, Value::Null);
        } else {
            assert_eq!(
                spec.defaults.linux.map(Default::to_value),
                Some(o.linux_backup_default.clone()),
                "{}",
                spec.key
            );
        }
    }
    let with_backup = REGISTRY.iter().filter(|s| s.backup.is_some()).count();
    assert_eq!(with_backup, overlap.len(), "a backup row hw-backup does not map");
}

#[test]
fn validate_normalises_and_refuses() {
    assert_eq!(validate("advanced.typingSpeedWPM", &Value::Float(60.0)), Ok(Value::Int(60)));
    assert_eq!(
        validate("textOutput.clipboardRestoreDelaySeconds", &Value::Int(5)),
        Ok(Value::Float(5.0))
    );
    assert!(matches!(
        validate("advanced.typingSpeedWPM", &Value::Float(60.5)),
        Err(SettingError::WrongType { expected: SettingType::Int, .. })
    ));
    assert!(matches!(
        validate("advanced.typingSpeedWPM", &Value::Int(0)),
        Err(SettingError::OutOfRange { min: Some(_), max: Some(_), .. })
    ));
    // 2^63 does not fit an i64: refused, not saturated to i64::MAX.
    assert!(matches!(
        validate("advanced.maxRecordingDuration", &Value::Float(9_223_372_036_854_775_808.0)),
        Err(SettingError::WrongType { expected: SettingType::Int, .. })
    ));
    assert!(matches!(validate("nope", &Value::Null), Err(SettingError::UnknownKey { .. })));
    assert!(matches!(
        validate("streaming.provider", &Value::Text("grok".into())),
        Err(SettingError::NotAllowed { .. })
    ));
    assert!(matches!(
        validate("streaming.enabled", &Value::Null),
        Err(SettingError::NullNotAllowed { .. })
    ));
    assert!(matches!(
        validate("customEndpoints.endpoints", &Value::Text("[]".into())),
        Err(SettingError::WrongType { expected: SettingType::List, .. })
    ));
    assert!(matches!(
        validate("textOutput.clipboardRestoreDelaySeconds", &Value::Float(f64::NAN)),
        Err(SettingError::WrongType { .. })
    ));
}

#[test]
fn spellings_round_trip() {
    let xai = Value::Text("xai".into());
    assert_eq!(to_native(Platform::Linux, "streaming.provider", &xai), Ok(Value::Text("grok".into())));
    assert_eq!(to_native(Platform::Macos, "streaming.provider", &xai), Ok(xai.clone()));
    assert_eq!(to_canonical(Platform::Linux, "streaming.provider", &Value::Text("grok".into())), Ok(xai.clone()));
    assert!(matches!(
        to_canonical(Platform::Macos, "streaming.provider", &Value::Text("grok".into())),
        Err(SettingError::NotAllowed { .. })
    ));
    assert!(matches!(
        to_native(Platform::Windows, "streaming.provider", &Value::Text("parakeetLocal".into())),
        Err(SettingError::NotAllowed { .. })
    ));
    let dark = Value::Text("dark".into());
    assert_eq!(to_native(Platform::Windows, "appearance.theme", &dark), Ok(Value::Int(2)));
    assert_eq!(to_canonical(Platform::Windows, "appearance.theme", &Value::Int(2)), Ok(dark));
    assert!(matches!(
        to_native(Platform::Macos, "appearance.theme", &Value::Text("dark".into())),
        Err(SettingError::NotOnPlatform { .. })
    ));
    assert_eq!(find_native(Platform::Windows, "AutoPasteEnabled").map(|s| s.key), Some("textOutput.pasteResultText"));
}

#[test]
fn every_enum_value_round_trips_on_every_platform_that_offers_it() {
    for s in REGISTRY.iter().filter(|s| s.kind == SettingType::Enum) {
        for a in s.allowed {
            let canonical = Value::Text(a.canonical.to_string());
            for p in Platform::ALL {
                match a.on(p) {
                    Some(_) => {
                        let native = to_native(p, s.key, &canonical).unwrap();
                        assert_eq!(to_canonical(p, s.key, &native), Ok(canonical.clone()), "{} {}", s.key, a.canonical);
                    }
                    None if s.native_keys.on(p).is_some() => {
                        assert!(to_native(p, s.key, &canonical).is_err());
                    }
                    None => {}
                }
            }
        }
    }
}

#[test]
fn drift_flags() {
    assert!(find("storage.keepAudioFiles").unwrap().default_drift());
    assert!(!find("general.launchMinimized").unwrap().default_drift());
    assert!(find("streaming.provider").unwrap().spelling_drift());
    assert!(!find("streaming.cloudTier").unwrap().spelling_drift());
}
