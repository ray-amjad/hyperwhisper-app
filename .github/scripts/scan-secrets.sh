#!/usr/bin/env bash
# Scan the commits in BASE..HEAD for secrets with gitleaks (a pinned download).
#
#   bash .github/scripts/scan-secrets.sh <base> [<head>]
#
# It reads the patch of every commit, so removing a secret in a later commit does
# not clear it: the value is already in history. Rotate it. A value that is
# invented goes in the repo's .gitleaks.toml allowlist, or its fingerprint in
# .gitleaksignore.
set -euo pipefail

base="${1:?usage: scan-secrets.sh <base> [<head>]}"
head="${2:-HEAD}"

# gitleaks reports "no leaks found" for a range git cannot read, so check it here.
git merge-base --is-ancestor "$base" "$head" || {
  echo "scan-secrets: $base is not an ancestor of $head in this clone (a shallow clone?)" >&2
  exit 2
}

version="8.28.0"
sha256="a65b5253807a68ac0cafa4414031fd740aeb55f54fb7e55f386acb52e6a840eb" # linux_x64

if command -v gitleaks >/dev/null 2>&1; then
  gitleaks=gitleaks
else
  if [ "$(uname -s)-$(uname -m)" != "Linux-x86_64" ]; then
    echo "scan-secrets: install gitleaks $version first (only the Linux x64 download is pinned here)" >&2
    exit 2
  fi
  cache="${XDG_CACHE_HOME:-$HOME/.cache}/gitleaks-$version"
  gitleaks="$cache/gitleaks"
  if [ ! -x "$gitleaks" ]; then
    tmp="$(mktemp -d)"
    trap 'rm -rf "$tmp"' EXIT
    curl -sSfL --retry 3 --connect-timeout 10 --max-time 60 -o "$tmp/gitleaks.tgz" \
      "https://github.com/gitleaks/gitleaks/releases/download/v${version}/gitleaks_${version}_linux_x64.tar.gz"
    echo "$sha256  $tmp/gitleaks.tgz" | sha256sum -c --quiet -
    tar -xzf "$tmp/gitleaks.tgz" -C "$tmp" gitleaks
    mkdir -p "$cache"
    install -m 0755 "$tmp/gitleaks" "$gitleaks"
  fi
fi

echo "Scanning $(git rev-list --count "$base..$head") commits for secrets ($(git rev-parse --short "$base")..$(git rev-parse --short "$head"))"
"$gitleaks" git --log-opts "$base..$head" --redact --no-banner .
