#!/usr/bin/env bash
# Every check a change needs before it is pushed. GitHub runs no checks on a pull
# request or on main: only deploys, releases, a weekly dependency audit and a daily
# check of the download links.
#
#   bash tools/check.sh              the checks this change needs, by the files it touches
#   bash tools/check.sh --all        every check that runs on Linux
#   bash tools/check.sh --only TEXT  only the steps whose name contains TEXT
#   bash tools/check.sh --base REF   what the change is compared with (default origin/main)
#
# Run it on the exact commit you push, and put its last lines in the pull request.
# It runs every step, then lists what failed and exits 1.
#
# The macOS and Windows apps, and the Linux app's window and package tests, do not
# run here. When the change touches one, the last lines name the workflow to start
# by hand on the branch: gh workflow run macos-ci.yml --ref <branch>
set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT" || exit 2
base_ref=origin/main only="" all=false
while [ $# -gt 0 ]; do
  case "$1" in
    --all) all=true; shift ;;
    --only) only="$2"; shift 2 ;;
    --base) base_ref="$2"; shift 2 ;;
    -h | --help) sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "check: unknown option $1 (--help)" >&2; exit 2 ;;
  esac
done
BASE="$(git merge-base "$base_ref" HEAD)" || { echo "check: no merge base with $base_ref; fetch it (and unshallow a shallow clone)" >&2; exit 2; }
changed="$(git diff --no-renames --name-only "$BASE" HEAD)"
if [ -n "$(git status --porcelain)" ]; then echo "check: warning: uncommitted changes; the result is not proof for the commit" >&2; fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

touches() { grep -Eq "$1" <<< "$changed"; }
wants() { $all || touches "$1"; }

passed=0 failed=() todo=()
step() { # NAME COMMAND...
  local name="$1" start=$SECONDS
  shift
  [ -z "$only" ] || [[ "$name" == *"$only"* ]] || return 0
  echo "── $name"
  if (set -e; "$@") > "$WORK/log" 2>&1; then
    passed=$((passed + 1)); echo "   ok ($((SECONDS - start)) s)"
  else
    failed+=("$name"); grep -aE "^(FAIL|not ok|failed:)|Unhandled exception" "$WORK/log" | head -n 40; tail -n 80 "$WORK/log"; echo "   FAILED ($((SECONDS - start)) s)"
    return 1
  fi
}
at() { cd "$1"; shift; "$@"; }
journal() { python3 .github/scripts/validate_drizzle_journal.py --base "$BASE" --dir "$1"; }
nemotron_audio() {
  "${CXX:-c++}" -std=c++17 -O2 -DNDEBUG tools/parakeet-engine/nemotron_audio_test.cpp -o "$WORK/nemotron_audio_test" &&
    "$WORK/nemotron_audio_test"
}

dotnet_path() {
  if command -v dotnet > /dev/null 2>&1 && dotnet --list-sdks | grep -q '^10\.'; then return; fi
  export DOTNET_ROOT="$HOME/.cache/hyperwhisper-check/dotnet"
  export PATH="$DOTNET_ROOT:$PATH"
  [ -x "$DOTNET_ROOT/dotnet" ] && return
  curl -sSfL https://dot.net/v1/dotnet-install.sh -o "$WORK/dotnet-install.sh"
  bash "$WORK/dotnet-install.sh" --channel 10.0 --quality ga --install-dir "$DOTNET_ROOT"
}
dotnet_portable() {
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
  dotnet_path
  cargo build --manifest-path shared-core-rs/Cargo.toml --locked --release --target x86_64-unknown-linux-gnu -p hw-core
  install -Dm755 shared-core-rs/target/x86_64-unknown-linux-gnu/release/libhyperwhisper_core.so artifacts/linux-x64/libhyperwhisper_core.so
  export LD_LIBRARY_PATH="$ROOT/artifacts/linux-x64"
  local projects project bad=()
  mapfile -t projects < <(find app/shared-dotnet -mindepth 2 -maxdepth 2 -type f -path '*Tests/*.csproj' | sort)
  [ "${#projects[@]}" -gt 0 ]
  # A job started with `&` ignores Ctrl-C, and the Local API tests send that signal.
  for project in "${projects[@]}"; do
    dotnet build "$project" --configuration Release -p:TreatWarningsAsErrors=true &&
      env --default-signal=INT,QUIT dotnet run --project "$project" --configuration Release --no-build || bad+=("$project")
  done
  [ "${#bad[@]}" -eq 0 ] || { printf 'failed: %s\n' "${bad[@]}"; return 1; }
}
backup_fixtures() {
  local fixture
  for fixture in shared-backup/examples/*.hwbackup.json; do
    npx --yes ajv-cli@5.0.0 validate --spec=draft2020 --strict=false \
      -s shared-backup/hyperwhisper-backup.schema.json -d "$fixture"
  done
}

step "secrets in the new commits" bash .github/scripts/scan-secrets.sh "$BASE" HEAD
step "migration order: the check itself" bash .github/scripts/test_validate_drizzle_journal.sh
step "migration order: Postgres" journal nextjs/drizzle
step "migration order: D1" journal nextjs/drizzle-d1
step "closed patterns" npx --yes --package @ast-grep/cli@0.51.4 ast-grep scan
step "model names" tools/check-model-name-literals.sh
step "bindings" tools/check-binding-drift.sh

if wants '^tools/parakeet-engine/'; then
  step "Nemotron audio (Release)" nemotron_audio
fi

if wants '^(hyperwhisper-cloud|shared-app-classification|shared-models|shared-conformance)/|^nextjs/lib/credits-per-minute\.ts$|^\.github/workflows/cloud-'; then
  step "cloud: install" at hyperwhisper-cloud bun install --frozen-lockfile &&
    { step "cloud: typecheck" at hyperwhisper-cloud bun run typecheck; step "cloud: tests" at hyperwhisper-cloud bun test src; }
fi
if wants '^(nextjs|shared-app-classification|shared-models|shared-types)/|^hyperwhisper-cloud/src/lib/constants\.ts$|^app/macos/hyperwhisper/Managers/(ModelLibraryManager\.swift|Transcription/Models/)|StreamingProviderStrategy\.swift$|ModeLanguageSettings\.swift$|^app/windows/HyperWhisper/(Models/(WhisperModelInfo|ParakeetModelInfo|StreamingTranscriptionProvider)|Services/ModelLibraryManager)\.cs$'; then
  if step "website: install" at nextjs npm ci; then
    step "website: typecheck" at nextjs npm run typecheck
    step "website: lint" at nextjs npm run lint
    step "website: tests" at nextjs npm test
    step "website: D1 tests" at nextjs npm run test:d1
    step "website: appcasts" at nextjs npm run validate-appcasts
    step "website: Worker build" at nextjs env NODE_OPTIONS=--max-old-space-size=8192 npm run cf:build
    step "website: startup" at nextjs node scripts/check-startup.mjs
    step "short customer texts: the check itself" node tools/check-copy-length.mjs --self-test
  fi
fi
if wants '^nextjs/|^app/macos/hyperwhisper/Localizations/Base\.lproj/'; then
  step "short customer texts" node tools/check-copy-length.mjs --base "$BASE"
fi
if wants '^(shared-core-rs|shared-conformance|shared-app-classification|shared-models)/'; then
  step "shared core: tests" at shared-core-rs cargo test --locked
  step "shared core: clippy" at shared-core-rs cargo clippy --locked --all-targets -- -D warnings
fi
# What deps-audit.yml fails on once a week, for the two server surfaces.
if wants '^nextjs/(package(-lock)?\.json|\.npmrc)$'; then step "website: advisories" at nextjs npm audit --omit=dev --audit-level high; fi
if wants '^hyperwhisper-cloud/(package\.json|bun\.lock)$'; then step "cloud: advisories" at hyperwhisper-cloud bun audit --audit-level=high; fi
if wants '^nextjs/scripts/check-appcast-enclosures\.js$'; then step "download links" at nextjs node scripts/check-appcast-enclosures.js; fi
if wants '^shared-backup/'; then step "backup fixtures" backup_fixtures; fi
if wants '^(app/shared-dotnet|app/linux|shared-core-rs|shared-conformance|shared-app-classification|shared-models)/|^app/windows/HyperWhisper/(Resources/Strings|Resources/translation-status|Data/|Migrations/)'; then
  step "shared .NET tests" dotnet_portable
fi
if wants '^\.github/workflows/linux-|^\.github/scripts/test-linux-release-policy\.py$'; then
  step "Linux release policy" python3 .github/scripts/test-linux-release-policy.py
fi

shared='shared-core-rs|shared-app-classification|shared-models|shared-prompts|shared-conformance'
if touches "^(app/macos|$shared)/|^\.github/workflows/macos-ci\.yml$"; then todo+=(macos-ci.yml); fi
if touches "^(app/windows|app/shared-dotnet|$shared)/|^\.github/workflows/windows-ci\.yml$"; then todo+=(windows-ci.yml); fi
if touches "^(app/linux|app/shared-dotnet|packaging/linux|shared-backup|tools/parakeet-engine-dotnet[^/]*|$shared)/|^\.github/workflows/linux-(ci|release)\.yml$"; then todo+=(linux-ci.yml); fi

echo
echo "check.sh at $(git rev-parse --short HEAD) against $(git rev-parse --short "$BASE"): $passed passed, ${#failed[@]} failed"
for f in "${failed[@]}"; do echo "  FAILED: $f"; done
for w in "${todo[@]}"; do echo "  also needed, start it by hand: gh workflow run $w --ref $(git branch --show-current)"; done
if [ $((passed + ${#failed[@]})) -eq 0 ]; then echo "check: no step matches '$only', or this change does not need it" >&2; exit 2; fi
[ "${#failed[@]}" -eq 0 ]
