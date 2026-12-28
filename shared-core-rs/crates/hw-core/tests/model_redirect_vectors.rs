//! Conformance-vector tests for the retired post-processing model redirects and
//! the live-only cloud-STT model ids.
//!
//! `shared-conformance/pp-model-redirect-vectors.json` and
//! `shared-conformance/live-only-models.json` used to pin three hand copies
//! each. The table now lives in `hw_catalog::model_redirect`, and this test
//! reads the files from disk and replays them through the exported functions,
//! for every head, the way the Swift, shared-dotnet and Windows suites replay
//! them through their own call sites.

use std::path::PathBuf;

use hyperwhisper_core::ffi_model_redirect::{
    cloud_stt_is_live_only_model, cloud_stt_live_only_model_ids, pp_migrate_model_id,
    HwPpPlatform,
};
use serde::Deserialize;

fn read(name: &str) -> String {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance")
        .join(name);
    std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("read {}: {e}", path.display()))
}

#[derive(Deserialize)]
struct Row {
    provider: String,
    from: String,
    to: String,
    platforms: Option<Vec<String>>,
}

#[derive(Deserialize)]
struct Redirects {
    vectors: Vec<Row>,
}

const HEADS: [(HwPpPlatform, &str); 3] = [
    (HwPpPlatform::Macos, "macos"),
    (HwPpPlatform::Windows, "windows"),
    (HwPpPlatform::Linux, "linux"),
];

#[test]
fn every_redirect_row_resolves_on_the_heads_that_carry_it() {
    let file: Redirects = serde_json::from_str(&read("pp-model-redirect-vectors.json")).unwrap();
    assert!(file.vectors.len() >= 40, "pp-model-redirect-vectors.json looks truncated");

    for row in &file.vectors {
        for (platform, key) in HEADS {
            let carried = row
                .platforms
                .as_ref()
                .is_none_or(|list| list.iter().any(|p| p == key));
            let want = if carried { &row.to } else { &row.from };
            assert_eq!(
                &pp_migrate_model_id(platform, Some(row.provider.clone()), row.from.clone()),
                want,
                "{key}/{}: {}",
                row.provider,
                row.from
            );
            assert_eq!(
                &pp_migrate_model_id(platform, None, row.from.clone()),
                want,
                "{key}/any provider: {}",
                row.from
            );
            // Another provider's row never applies.
            assert_eq!(
                pp_migrate_model_id(platform, Some("hyperwhisper".into()), row.from.clone()),
                row.from,
                "{key}: {} redirected under the wrong provider",
                row.from
            );
            // One hop: the target is never itself redirected.
            assert_eq!(
                pp_migrate_model_id(platform, None, row.to.clone()),
                row.to,
                "{key}: {} chains",
                row.to
            );
        }
    }
}

#[test]
fn an_unknown_id_comes_back_unchanged() {
    for (platform, _) in HEADS {
        assert_eq!(
            pp_migrate_model_id(platform, Some("groq".into()), "no-such-model".into()),
            "no-such-model"
        );
        assert_eq!(pp_migrate_model_id(platform, None, String::new()), "");
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LiveOnly {
    live_only_model_ids: Vec<String>,
    not_live_only: Vec<String>,
}

#[test]
fn live_only_ids_match_the_shared_file() {
    let file: LiveOnly = serde_json::from_str(&read("live-only-models.json")).unwrap();
    assert!(!file.live_only_model_ids.is_empty());

    let mut want = file.live_only_model_ids.clone();
    want.sort();
    let mut got = cloud_stt_live_only_model_ids();
    got.sort();
    assert_eq!(got, want);

    for id in &file.live_only_model_ids {
        assert!(cloud_stt_is_live_only_model(Some(id.clone())), "{id}");
        assert!(
            cloud_stt_is_live_only_model(Some(format!("  {}  ", id.to_uppercase()))),
            "{id} padded and upper-cased"
        );
    }
    for id in &file.not_live_only {
        assert!(!cloud_stt_is_live_only_model(Some(id.clone())), "{id}");
    }
    for blank in [None, Some(String::new()), Some("   ".to_string())] {
        assert!(!cloud_stt_is_live_only_model(blank.clone()), "{blank:?}");
    }
}
