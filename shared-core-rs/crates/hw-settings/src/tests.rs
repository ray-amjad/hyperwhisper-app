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

#[test]
fn read_aliases_name_real_values_on_platforms_that_have_the_row() {
    for s in REGISTRY {
        for r in s.read_aliases {
            assert!(s.native_keys.on(r.platform).is_some(), "{}: alias on a missing platform", s.key);
            assert!(
                s.allowed.iter().any(|a| a.canonical == r.canonical && a.on(r.platform).is_some()),
                "{}: alias {} -> {} is not offered",
                s.key,
                r.stored,
                r.canonical
            );
        }
        for p in s.case_insensitive_read.iter().chain(s.trimmed_read).chain(s.null_as_false) {
            assert!(s.native_keys.on(*p).is_some(), "{}: read rule on a missing platform", s.key);
        }
    }
}

#[test]
fn to_canonical_reads_like_the_apps_readers() {
    let text = |s: &str| Value::Text(s.into());
    // Linux reads the macOS/Windows provider spellings, trimmed, any case.
    assert_eq!(to_canonical(Platform::Linux, "streaming.provider", &text("xai")), Ok(text("xai")));
    assert_eq!(
        to_canonical(Platform::Linux, "streaming.provider", &text(" hyperwhisperCloud ")),
        Ok(text("hyperwhisperCloud"))
    );
    assert_eq!(to_canonical(Platform::Linux, "streaming.provider", &text("GROK")), Ok(text("xai")));
    // macOS decodes raw values exactly.
    assert!(matches!(
        to_canonical(Platform::Macos, "streaming.provider", &text("XAI")),
        Err(SettingError::NotAllowed { .. })
    ));
    // Windows ignores case but does not trim the media-control mode.
    assert_eq!(
        to_canonical(Platform::Windows, "sound.mediaWhileRecording", &text("MUTEAUDIO")),
        Ok(text("muteAudio"))
    );
    assert!(to_canonical(Platform::Windows, "sound.mediaWhileRecording", &text(" muteAudio")).is_err());
    assert_eq!(
        to_canonical(Platform::Linux, "models.localWhisperBackend", &text("CUDA")),
        Ok(text("cuda12"))
    );
    // Every platform reads the cloud tier trimmed and ignoring case.
    for p in Platform::ALL {
        for stored in [" geminiTranscribe ", "GEMINITRANSCRIBE", "\tgeminitranscribe\n"] {
            assert_eq!(
                to_canonical(p, "streaming.cloudTier", &text(stored)),
                Ok(text("geminiTranscribe")),
                "{p:?} {stored:?}"
            );
        }
        // Whitespace-only is unknown, not the default: the contract refuses it.
        for stored in ["", "   ", "\t\n"] {
            assert!(
                matches!(
                    to_canonical(p, "streaming.cloudTier", &text(stored)),
                    Err(SettingError::NotAllowed { .. })
                ),
                "{p:?} {stored:?}"
            );
        }
    }
    // Linux also reads hw-backup's legacy tier aliases that land on a live tier.
    assert_eq!(
        to_canonical(Platform::Linux, "streaming.cloudTier", &text(" GoogleChirp3 ")),
        Ok(text("geminiTranscribe"))
    );
    assert_eq!(to_canonical(Platform::Linux, "streaming.cloudTier", &text("deepgram")), Ok(text("deepgramNova3")));
    assert!(to_canonical(Platform::Macos, "streaming.cloudTier", &text("googleChirp3")).is_err());
}

#[test]
fn cleared_macos_shortcut_is_null() {
    for key in ["shortcuts.toggleRecording", "shortcuts.cancelRecording", "shortcuts.changeMode", "streaming.shortcut"] {
        assert_eq!(to_canonical(Platform::Macos, key, &Value::Bool(false)), Ok(Value::Null), "{key}");
        assert_eq!(to_native(Platform::Macos, key, &Value::Null), Ok(Value::Bool(false)), "{key}");
        assert_eq!(to_native(Platform::Windows, key, &Value::Null), Ok(Value::Null), "{key}");
        assert!(matches!(
            to_canonical(Platform::Windows, key, &Value::Bool(false)),
            Err(SettingError::WrongType { .. })
        ));
    }
}

#[test]
fn errors_list_the_values_the_caller_can_pass() {
    // to_native takes canonical text, so it lists canonical values.
    assert_eq!(
        to_native(Platform::Windows, "shortcuts.pushToTalkMode", &Value::Text("fn".into())),
        Err(SettingError::NotAllowed {
            key: "shortcuts.pushToTalkMode".into(),
            allowed: vec!["disabled".into(), "modifier".into(), "custom".into()],
        })
    );
    // to_canonical takes native values, so it lists native ones.
    assert_eq!(
        to_canonical(Platform::Windows, "shortcuts.pushToTalkMode", &Value::Int(7)),
        Err(SettingError::NotAllowed {
            key: "shortcuts.pushToTalkMode".into(),
            allowed: vec!["0".into(), "1".into(), "2".into()],
        })
    );
}

#[test]
fn int_enum_reads_a_whole_float() {
    assert_eq!(
        to_canonical(Platform::Windows, "appearance.theme", &Value::Float(2.0)),
        Ok(Value::Text("dark".into()))
    );
    for v in [Value::Float(2.5), Value::Text("2".into()), Value::Bool(true)] {
        assert_eq!(
            to_canonical(Platform::Windows, "appearance.theme", &v),
            Err(SettingError::WrongType { key: "appearance.theme".into(), expected: SettingType::Int }),
            "{v:?}"
        );
    }
}
