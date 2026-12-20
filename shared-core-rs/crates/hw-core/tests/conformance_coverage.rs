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
//! | Windows | a project run by an active (not `#`-commented) `dotnet run --project`    |
//! |         | step in `windows-ci.yml` whose `.cs` files name it (the SmokeTests       |
//! |         | `Program.cs` counts only through its step)                               |
//!
//! "Naming the file" means the file name (for example `stats-vectors.json`)
//! appears in code, not only in a comment: a test whose comment says its
//! expectations "come from" a vector file but that hard-codes them does not
//! count. It is still deliberately coarse: it proves somebody wired the
//! file in, not that every row is asserted; each per-area vector test owns that.
//! A name that appears only in a message string or an attribute (for example
//! `#[ignore = "regenerates x.json"]`) still counts; that miss is accepted.
//!
//! Today's known gaps live in [`KNOWN_GAPS`]:
//!
//! * a missing consumer that is NOT on the list fails (a new vector file must
//!   reach all four heads, or name its gap here with a reason);
//! * a gap on the list that is now covered only WARNS (on stderr, naming the
//!   entry to delete). It cannot fail: a macOS- or Windows-only PR can close a
//!   gap without running this test, and failing would turn the next unrelated
//!   shared-core PR red. Delete the entry when you see the warning.
//!
//! The test reads files outside `shared-core-rs/`, so it needs the whole
//! repository checked out (every CI job that runs `cargo test` does a full
//! checkout). The workflows that run `cargo test` do not trigger on every path
//! this test reads (`app/macos/hyperwhisperTests`, the SmokeTests,
//! `windows-ci.yml`), so a gap opened by a PR touching only those paths is
//! caught by the next PR that does run it.

use std::io::Write;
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
/// prints a warning naming it until you do.
const KNOWN_GAPS: &[(&str, Head, &str)] = &[
    // macOS removed streaming mode (19 Dec 2026), so no Swift test replays the
    // live reconnect policy any more. The vectors go with the Rust live code.
    (
        "live-reconnect-vectors.json",
        Head::Swift,
        "macOS no longer has streaming mode",
    ),
    // The Mistral Voxtral Realtime live protocol is core-only so far (PR #3121):
    // no head opens a Mistral socket yet, so only the Rust core replays it.
    (
        "mistral-live-frame-vectors.json",
        Head::Swift,
        "Mistral live is core-only; no macOS head yet",
    ),
    (
        "mistral-live-frame-vectors.json",
        Head::Dotnet,
        "Mistral live is core-only; no .NET head yet",
    ),
    (
        "mistral-live-frame-vectors.json",
        Head::Windows,
        "Mistral live is core-only; no Windows head yet",
    ),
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
        "Windows and Linux no longer have streaming mode",
    ),
    (
        "live-frame-vectors.json",
        Head::Windows,
        "Windows and Linux no longer have streaming mode",
    ),
    // Windows and Linux removed streaming mode (19 Dec 2026), so no .NET or
    // Windows test replays the live reconnect policy any more. The vectors go
    // with the Rust live code.
    (
        "live-reconnect-vectors.json",
        Head::Dotnet,
        "Windows and Linux no longer have streaming mode",
    ),
    (
        "live-reconnect-vectors.json",
        Head::Windows,
        "Windows and Linux no longer have streaming mode",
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

/// The projects an active `dotnet run --project <dir>` step in `windows-ci.yml`
/// names, relative to the repository root. A `#`-commented line is skipped, so
/// commenting a step out opens a gap.
fn windows_ci_projects(yaml: &str) -> Vec<&str> {
    yaml.lines()
        .filter(|line| !line.trim_start().starts_with('#'))
        .filter_map(|line| line.split("dotnet run --project").nth(1))
        .filter_map(|rest| rest.split_whitespace().next())
        .collect()
}

/// The `.cs` files of every project `windows-ci.yml` runs.
fn windows_sources(root: &Path) -> Vec<Source> {
    let workflow = root.join(".github/workflows/windows-ci.yml");
    let yaml = fs::read_to_string(&workflow)
        .unwrap_or_else(|e| panic!("read {}: {e}", workflow.display()));
    let mut paths = Vec::new();
    for project in windows_ci_projects(&yaml) {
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
    let mut closed = Vec::new();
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
                (false, true) => closed.push(format!(
                    "{file}: the {head:?} gap is closed (consumed by {}). Delete the \
                     KNOWN_GAPS entry ({file:?}, Head::{head:?}) in {}",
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

    // Warn, do not fail: the PR that closed the gap may not have run this test
    // (see the module docs), and failing here would blame a later PR.
    for msg in &closed {
        // `eprintln!` is captured by the test harness and never reaches the CI log;
        // writing to the stderr handle directly bypasses the capture.
        let _ = writeln!(std::io::stderr(), "warning: stale KNOWN_GAPS entry. {msg}");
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

#[test]
fn mentions_in_code_ignores_comments() {
    let f = "x-vectors.json";
    // Code mentions count, including inside a string literal.
    assert!(mentions_in_code(r#"let v = load("x-vectors.json");"#, f));
    assert!(mentions_in_code(
        "let v = load(\"x-vectors.json\"); // load the vectors",
        f
    ));
    // Comment-only mentions do not.
    assert!(!mentions_in_code("// expectations come from x-vectors.json", f));
    assert!(!mentions_in_code("    /// see x-vectors.json", f));
    assert!(!mentions_in_code("/* x-vectors.json */", f));
    assert!(!mentions_in_code(" * copied from x-vectors.json", f));
    assert!(!mentions_in_code("let v = 1; // copied from x-vectors.json", f));
    assert!(!mentions_in_code("let v = 1;", f));
    // Known, accepted misses: a message string counts, and a `//` earlier on
    // the line (here inside a URL) hides a real mention.
    assert!(mentions_in_code(r#"assert(ok, "copied from x-vectors.json");"#, f));
    assert!(!mentions_in_code(
        r#"fetch("https://h/x"); load("x-vectors.json");"#,
        f
    ));
}

#[test]
fn windows_ci_skips_commented_steps() {
    let yaml = "\
      - name: Smoke
        run: dotnet run --project app/windows/HyperWhisper.SmokeTests -c Release
      # - name: Flaky
      #   run: dotnet run --project app/shared-dotnet/Flaky.Tests -c Release
        # run: dotnet run --project app/shared-dotnet/Indented.Tests -c Release
";
    assert_eq!(
        windows_ci_projects(yaml),
        vec!["app/windows/HyperWhisper.SmokeTests"]
    );
}
