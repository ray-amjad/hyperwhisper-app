//! Coverage gate for `shared-conformance/`.
//!
//! Every golden vector file in `shared-conformance/*.json` is a cross-platform
//! contract: one answer, pinned once, that each head must reproduce. A vector
//! file only protects a platform that actually loads it. This test lists the
//! directory and checks that every file has a consumer in each of four places:
//!
//! | Head    | Counts as a consumer                                                     |
//! |---------|--------------------------------------------------------------------------|
//! | Rust    | a `.rs` file under `shared-core-rs/crates/*/{src,tests}` naming the file |
//! | Swift   | a `.swift` file under `app/macos/hyperwhisperTests` naming the file      |
//! | .NET    | a `.cs` file under `app/shared-dotnet` or `app/linux` naming the file    |
//! | Windows | `app/windows/HyperWhisper.SmokeTests/Program.cs` naming the file, or a   |
//! |         | project run by `dotnet run --project` in `windows-ci.yml` whose `.cs`    |
//! |         | files name it                                                            |
//!
//! "Naming the file" means the file name (for example `stats-vectors.json`)
//! appears in code, not only in a comment: a test whose comment says its
//! expectations "come from" a vector file but that hard-codes them does not
//! count. It is still deliberately coarse: it proves somebody wired the
//! file in, not that every row is asserted; each per-area vector test owns that.
//!
//! Today's known gaps live in [`KNOWN_GAPS`]. The list is two-way strict:
//!
//! * a missing consumer that is NOT on the list fails (a new vector file must
//!   reach all four heads, or name its gap here with a reason);
//! * a gap on the list that is now covered ALSO fails, so the entry is deleted
//!   in the same pull request that closes it and the list only shrinks.
//!
//! The test reads files outside `shared-core-rs/`, so it needs the whole
//! repository checked out (every CI job that runs `cargo test` does a full
//! checkout).

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Head {
    Rust,
    Swift,
    Dotnet,
    Windows,
}

/// Vector files that are knowingly not consumed by one head yet. Each entry is
/// `(file name, head, why)`. Delete an entry when its gap closes; the test
/// fails until you do.
const KNOWN_GAPS: &[(&str, Head, &str)] = &[
    // The completion policy is consumed by the Rust core, the macOS app and the
    // cloud backend. No .NET head reads it yet, so neither does Windows.
    (
        "completion-vectors.json",
        Head::Dotnet,
        "no .NET consumer of the completion policy yet",
    ),
    (
        "completion-vectors.json",
        Head::Windows,
        "no .NET consumer, so nothing to replay on Windows",
    ),
    // CompletionPolicyTests.swift spot-checks a hand-copied sample of the
    // completion cases; it does not load the file.
    (
        "completion-vectors.json",
        Head::Swift,
        "the Swift test hand-copies a sample instead of loading the file",
    ),
    // The live socket frames are pinned by the Rust test only. The Swift, .NET
    // and Windows tests copy the expected frames by hand (their comments point
    // at the file) instead of loading it.
    (
        "live-frame-vectors.json",
        Head::Swift,
        "RustLiveStreamingStrategyTests hand-copies the expected frames",
    ),
    (
        "live-frame-vectors.json",
        Head::Dotnet,
        "SharedCore.Tests hand-copies the expected frames",
    ),
    (
        "live-frame-vectors.json",
        Head::Windows,
        "the SmokeTests replay hand-copies the expected frames",
    ),
    // The live-only model list is read by the .NET catalog bridge only. The
    // Rust core and the macOS app do not load it yet.
    (
        "live-only-models.json",
        Head::Rust,
        "no Rust implementation of the live-only model list yet",
    ),
    (
        "live-only-models.json",
        Head::Swift,
        "the macOS app does not read the live-only model list yet",
    ),
    // Post-processing model redirects are still native in Swift and .NET.
    (
        "pp-model-redirect-vectors.json",
        Head::Rust,
        "no Rust implementation of post-processing model redirects yet",
    ),
];

fn repo_root() -> PathBuf {
    // crates/hw-core -> crates -> shared-core-rs -> repository root
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .ancestors()
        .nth(3)
        .expect("hw-core sits three levels below the repository root")
        .to_path_buf()
}

/// Every file under `dir` (recursively) whose extension is `ext`. Build output
/// directories are skipped so a local build cannot fake a consumer.
fn files_with_ext(dir: &Path, ext: &str, out: &mut Vec<PathBuf>) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let name = entry.file_name();
        let name = name.to_string_lossy();
        if path.is_dir() {
            if matches!(name.as_ref(), "target" | "bin" | "obj" | ".build" | "node_modules")
                || name.starts_with('.')
            {
                continue;
            }
            files_with_ext(&path, ext, out);
        } else if path.extension().is_some_and(|e| e == ext) {
            out.push(path);
        }
    }
}

/// One searchable file: its path (for messages) and its text.
struct Source {
    path: PathBuf,
    text: String,
}

fn load(paths: Vec<PathBuf>) -> Vec<Source> {
    paths
        .into_iter()
        .filter_map(|path| {
            let text = fs::read_to_string(&path).ok()?;
            Some(Source { path, text })
        })
        .collect()
}

fn require_dir(path: &Path) -> &Path {
    assert!(
        path.is_dir(),
        "conformance coverage needs the whole repository checked out; missing {}",
        path.display()
    );
    path
}

fn rust_sources(root: &Path) -> Vec<Source> {
    let crates = require_dir(&root.join("shared-core-rs/crates")).to_path_buf();
    let mut paths = Vec::new();
    for krate in fs::read_dir(&crates).expect("read crates dir").flatten() {
        for sub in ["src", "tests"] {
            files_with_ext(&krate.path().join(sub), "rs", &mut paths);
        }
    }
    // This file names every gap; it must not count as a consumer of them.
    let me = Path::new(file!()).file_name().expect("file name");
    paths.retain(|p| p.file_name() != Some(me));
    load(paths)
}

fn swift_sources(root: &Path) -> Vec<Source> {
    let mut paths = Vec::new();
    files_with_ext(
        require_dir(&root.join("app/macos/hyperwhisperTests")),
        "swift",
        &mut paths,
    );
    load(paths)
}

fn dotnet_sources(root: &Path) -> Vec<Source> {
    let mut paths = Vec::new();
    for dir in ["app/shared-dotnet", "app/linux"] {
        files_with_ext(require_dir(&root.join(dir)), "cs", &mut paths);
    }
    load(paths)
}

/// The SmokeTests replay plus every project `windows-ci.yml` runs with
/// `dotnet run --project <dir>`.
fn windows_sources(root: &Path) -> Vec<Source> {
    let workflow = root.join(".github/workflows/windows-ci.yml");
    let yaml = fs::read_to_string(&workflow)
        .unwrap_or_else(|e| panic!("read {}: {e}", workflow.display()));
    let mut paths = vec![root.join("app/windows/HyperWhisper.SmokeTests/Program.cs")];
    assert!(paths[0].is_file(), "missing {}", paths[0].display());
    for line in yaml.lines() {
        let Some(rest) = line.split("dotnet run --project").nth(1) else {
            continue;
        };
        let Some(project) = rest.split_whitespace().next() else {
            continue;
        };
        let project = root.join(project);
        // `--project` may name the directory or the .csproj itself.
        let dir = if project.is_dir() {
            project
        } else {
            project.parent().map(Path::to_path_buf).unwrap_or(project)
        };
        files_with_ext(&dir, "cs", &mut paths);
    }
    load(paths)
}

/// True when `file_name` appears in CODE on some line of `text`: not on a
/// comment line (`//`, `///`, `/*`, ` * `) and not after a trailing `//`. A
/// comment that only mentions a vector file ("expectations come from
/// x-vectors.json") is not a consumer; a string literal that names it is.
fn mentions_in_code(text: &str, file_name: &str) -> bool {
    text.lines().any(|line| {
        let trimmed = line.trim_start();
        if trimmed.starts_with("//") || trimmed.starts_with("/*") || trimmed.starts_with('*') {
            return false;
        }
        match (line.find(file_name), line.find("//")) {
            (Some(at), Some(comment)) => at < comment,
            (Some(_), None) => true,
            (None, _) => false,
        }
    })
}

fn consumers<'a>(sources: &'a [Source], file_name: &str) -> Vec<&'a Path> {
    sources
        .iter()
        .filter(|s| mentions_in_code(&s.text, file_name))
        .map(|s| s.path.as_path())
        .collect()
}

fn vector_files(root: &Path) -> Vec<String> {
    let dir = require_dir(&root.join("shared-conformance")).to_path_buf();
    let mut names: Vec<String> = fs::read_dir(&dir)
        .expect("read shared-conformance")
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| n.ends_with(".json"))
        .collect();
    names.sort();
    names
}

#[test]
fn every_vector_file_has_a_consumer_on_every_head() {
    let root = repo_root();
    let files = vector_files(&root);
    assert!(!files.is_empty(), "shared-conformance/ holds no .json files");

    let heads: [(Head, Vec<Source>); 4] = [
        (Head::Rust, rust_sources(&root)),
        (Head::Swift, swift_sources(&root)),
        (Head::Dotnet, dotnet_sources(&root)),
        (Head::Windows, windows_sources(&root)),
    ];
    let allowed: BTreeSet<(&str, Head)> = KNOWN_GAPS.iter().map(|&(f, h, _)| (f, h)).collect();

    let mut problems = Vec::new();
    for file in &files {
        for (head, sources) in &heads {
            let found = consumers(sources, file);
            let gap_listed = allowed.contains(&(file.as_str(), *head));
            match (found.is_empty(), gap_listed) {
                (true, false) => problems.push(format!(
                    "{file}: no {head:?} consumer. Load it from a {head:?} test, or add \
                     ({file:?}, Head::{head:?}, \"<why>\") to KNOWN_GAPS in {}",
                    file!()
                )),
                (false, true) => problems.push(format!(
                    "{file}: the {head:?} gap is closed (consumed by {}). Delete its \
                     KNOWN_GAPS entry in {}",
                    found[0].strip_prefix(&root).unwrap_or(found[0]).display(),
                    file!()
                )),
                _ => {}
            }
        }
    }

    // A gap naming a file that no longer exists is stale too.
    for (file, head, _) in KNOWN_GAPS {
        if !files.iter().any(|f| f == file) {
            problems.push(format!(
                "KNOWN_GAPS names {file} ({head:?}), which is not in shared-conformance/"
            ));
        }
    }

    assert!(
        problems.is_empty(),
        "shared-conformance coverage:\n  {}",
        problems.join("\n  ")
    );
}

#[test]
fn known_gaps_have_reasons_and_no_duplicates() {
    let mut seen = BTreeSet::new();
    for (file, head, why) in KNOWN_GAPS {
        assert!(!why.trim().is_empty(), "{file} ({head:?}) needs a reason");
        assert!(seen.insert((*file, *head)), "{file} ({head:?}) listed twice");
    }
}
