//! Conformance-vector test for the BYOK post-processing model picker rows.
//!
//! `shared-conformance/pp-model-list.json` is the list every head builds its
//! picker from (`hw_catalog::pp_model_list`). This test reads the file from
//! disk and replays each head's `order` through the export, the way the
//! Swift, shared-dotnet and Windows suites replay it through their own picker
//! APIs.

use std::path::PathBuf;

use hyperwhisper_core::ffi_model_redirect::HwPpPlatform;
use hyperwhisper_core::ffi_pp_model_list::{pp_default_model_id, pp_model_rows};
use serde::Deserialize;

fn read(name: &str) -> String {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance")
        .join(name);
    std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("read {}: {e}", path.display()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Row {
    provider: String,
    id: String,
    display_name: String,
    description: Option<String>,
    macos_description: Option<String>,
    macos_description_key: Option<String>,
}

#[derive(Deserialize)]
struct Order {
    macos: Vec<String>,
    windows: Vec<String>,
    linux: Vec<String>,
}

#[derive(Deserialize)]
struct File {
    rows: Vec<Row>,
    order: Order,
}

#[test]
fn every_head_shows_its_order() {
    let file: File = serde_json::from_str(&read("pp-model-list.json")).expect("parse");
    for (platform, keys) in [
        (HwPpPlatform::Macos, &file.order.macos),
        (HwPpPlatform::Windows, &file.order.windows),
        (HwPpPlatform::Linux, &file.order.linux),
    ] {
        let got = pp_model_rows(platform);
        let got_keys: Vec<String> = got.iter().map(|r| format!("{}:{}", r.provider, r.id)).collect();
        assert_eq!(&got_keys, keys, "{platform:?} order");
        for row in &got {
            let want = file
                .rows
                .iter()
                .find(|r| r.provider == row.provider && r.id == row.id)
                .expect("row");
            assert_eq!(row.display_name, want.display_name);
            let (desc, is_key) = match platform {
                HwPpPlatform::Macos => match (&want.macos_description_key, &want.macos_description) {
                    (Some(k), _) => (k.clone(), true),
                    (None, Some(t)) => (t.clone(), false),
                    _ => (want.description.clone().unwrap_or_default(), false),
                },
                HwPpPlatform::Windows => (want.description.clone().unwrap_or_default(), false),
                HwPpPlatform::Linux => (String::new(), false),
            };
            assert_eq!(row.description, desc, "{platform:?} {}", row.id);
            assert_eq!(row.description_is_localization_key, is_key, "{platform:?} {}", row.id);
        }
        // Every provider a head shows has a default, and it is one of its rows.
        for row in &got {
            let default = pp_default_model_id(platform, row.provider.clone()).expect("default");
            assert!(got.iter().any(|r| r.provider == row.provider && r.id == default));
        }
    }
    assert_eq!(pp_default_model_id(HwPpPlatform::Linux, "local_llm".into()), None);
}
