#!/usr/bin/env bash
# The two checks a deploy still makes on the code it ships, before it migrates:
# no secret in the new commits, and no migration the database would skip. The
# rest of the checks run in the sandbox, before the merge (scripts/check.sh).
#
#   bash .github/scripts/deploy-guard.sh <deploy workflow file> [<migrations dir>...]
#
# "New" means everything since the last deploy that succeeded, not only this
# push: GitHub drops a waiting deploy when a newer one queues, so one deploy often
# ships the commits of several merges. Needs a full clone (fetch-depth: 0),
# GH_TOKEN with `actions: read`, REPO, and BEFORE (github.event.before).
set -euo pipefail

workflow="${1:?usage: deploy-guard.sh <deploy workflow file> [<migrations dir>...]}"
shift
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

usable() { [ -n "$1" ] && git merge-base --is-ancestor "$1" HEAD 2>/dev/null; }

# An answer that never came is not "no deploy yet": stop rather than check too little.
base="" answered=false
for try in 1 2 3; do
  if base="$(gh api "repos/$REPO/actions/workflows/$workflow/runs?branch=main&event=push&status=success&per_page=1" \
    --jq '.workflow_runs[0].head_sha // empty')"; then
    answered=true
    break
  fi
  sleep $((try * 10))
done
$answered || { echo "::error::Could not ask GitHub for the last successful deploy, so nothing was checked or deployed. Run this deploy again."; exit 1; }
if [ -z "$base" ]; then
  echo "::warning::GitHub lists no earlier successful deploy; checking only this push."
  base="${BEFORE:-}"
  usable "$base" || base="$(git rev-parse HEAD^)"
elif ! usable "$base"; then
  echo "::error::The last deployed commit, $base, is not in this commit's history, so what is new cannot be told. Nothing was deployed."
  exit 1
fi
echo "Checking everything after $(git rev-parse --short "$base")"
[ -z "${GITHUB_OUTPUT:-}" ] || echo "base=$base" >> "$GITHUB_OUTPUT" # for a later step's own check

bash "$here/scan-secrets.sh" "$base" HEAD

for dir in "$@"; do
  python3 "$here/validate_drizzle_journal.py" --base "$base" --dir "$dir"
done
