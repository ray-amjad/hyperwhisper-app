//! Conformance-vector tests for the local model registry.
//!
//! `shared-conformance/local-model-vectors.json` lists, per platform, exactly
//! what that platform downloaded before the registry moved into the shared core
//! (macOS `WhisperModelManager` / `LocalModelManager` / `Qwen3AsrModelManager`,
//! Windows `Models/*ModelInfo`, Linux `PortableModelCatalog`). The same file is
//! replayed by `LocalModelRegistryVectorTests` in Swift, the
//! `HyperWhisper.ModelManagement.Tests` harness on Linux and the Windows
//! SmokeTests.

use std::path::PathBuf;

use hyperwhisper_core::ffi_local_models::{
    local_model_download, local_model_downloads, HwLocalEngine, HwLocalLayout,
    HwLocalModelDownload, HwLocalPlatform,
};
use serde::Deserialize;

#[derive(Deserialize)]
struct Vectors {
    platforms: Platforms,
    lookups: Vec<Lookup>,
}

#[derive(Deserialize)]
struct Platforms {
    macos: Vec<Model>,
    windows: Vec<Model>,
    linux: Vec<Model>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Model {
    id: String,
    engine: String,
    layout: String,
    repo: String,
    revision: String,
    total_bytes: u64,
    total_bytes_exact: bool,
    files: Vec<File>,
    decision: String,
}

#[derive(Deserialize)]
struct File {
    path: String,
    url: String,
    bytes: Option<u64>,
    sha256: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Lookup {
    platform: String,
    query: String,
    expected_id: Option<String>,
}

fn vectors() -> Vectors {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../../shared-conformance/local-model-vectors.json");
    let json = std::fs::read_to_string(&path).expect("read local-model-vectors.json");
    serde_json::from_str(&json).expect("parse local-model-vectors.json")
}

fn platform(name: &str) -> HwLocalPlatform {
    match name {
        "macos" => HwLocalPlatform::Macos,
        "windows" => HwLocalPlatform::Windows,
        "linux" => HwLocalPlatform::Linux,
        other => panic!("unknown platform {other}"),
    }
}

fn engine_name(e: HwLocalEngine) -> &'static str {
    match e {
        HwLocalEngine::WhisperCpp => "whisperCpp",
        HwLocalEngine::SherpaTransducer => "sherpaTransducer",
        HwLocalEngine::SherpaQwen3 => "sherpaQwen3",
        HwLocalEngine::SherpaNemotron => "sherpaNemotron",
        HwLocalEngine::FluidAudio => "fluidAudio",
        HwLocalEngine::LlamaGguf => "llamaGguf",
        HwLocalEngine::SherpaCohere => "sherpaCohere",
    }
}

fn layout_name(l: HwLocalLayout) -> &'static str {
    match l {
        HwLocalLayout::SingleFile => "singleFile",
        HwLocalLayout::FixedFiles => "fixedFiles",
        HwLocalLayout::HuggingFaceTree => "huggingFaceTree",
    }
}

fn assert_same(actual: &HwLocalModelDownload, expected: &Model, platform: &str) {
    let at = format!("{platform} {}", expected.id);
    assert!(!expected.decision.is_empty(), "{at}: no decision note");
    assert_eq!(actual.id, expected.id, "{at}");
    assert_eq!(engine_name(actual.engine), expected.engine, "{at} engine");
    assert_eq!(layout_name(actual.layout), expected.layout, "{at} layout");
    assert_eq!(actual.repo, expected.repo, "{at} repo");
    assert_eq!(actual.revision, expected.revision, "{at} revision");
    assert_eq!(actual.total_bytes, expected.total_bytes, "{at} total bytes");
    assert_eq!(actual.total_bytes_exact, expected.total_bytes_exact, "{at} exact");
    assert_eq!(actual.files.len(), expected.files.len(), "{at} file count");
    for (a, e) in actual.files.iter().zip(&expected.files) {
        assert_eq!(a.path, e.path, "{at}");
        assert_eq!(a.url, e.url, "{at} {} url", e.path);
        assert_eq!(a.exact_bytes, e.bytes, "{at} {} bytes", e.path);
        assert_eq!(a.sha256, e.sha256, "{at} {} sha256", e.path);
    }
}

#[test]
fn every_platform_downloads_what_it_did_before() {
    let v = vectors();
    for (name, expected) in [
        ("macos", &v.platforms.macos),
        ("windows", &v.platforms.windows),
        ("linux", &v.platforms.linux),
    ] {
        let actual = local_model_downloads(platform(name));
        let ids: Vec<_> = actual.iter().map(|m| m.id.as_str()).collect();
        let want: Vec<_> = expected.iter().map(|m| m.id.as_str()).collect();
        assert_eq!(ids, want, "{name} model list");
        for (a, e) in actual.iter().zip(expected) {
            assert_same(a, e, name);
            let one = local_model_download(platform(name), e.id.clone()).expect("lookup by id");
            assert_eq!(&one, a, "{name} {} single lookup", e.id);
        }
    }
    assert!(v.platforms.windows.len() >= 20 && v.platforms.macos.len() >= 17);
}

#[test]
fn lookups_resolve_as_expected() {
    let v = vectors();
    assert!(v.lookups.len() >= 8);
    for l in &v.lookups {
        let got = local_model_download(platform(&l.platform), l.query.clone()).map(|m| m.id);
        assert_eq!(got, l.expected_id, "{} {:?}", l.platform, l.query);
    }
}
