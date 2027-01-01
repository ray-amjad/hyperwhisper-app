#!/usr/bin/env bash
# Fills the LOCAL D1 with the fixed parity rows. Run from nextjs/.
set -euo pipefail
sql="$(mktemp --suffix .sql)"; trap 'rm -f "$sql"' EXIT
h1="$(printf %s PARITY-KEY-0001-AAAA-BBBB | sha256sum | cut -d' ' -f1)"; h2="$(printf %s PARITY-KEY-0002-CCCC-DDDD | sha256sum | cut -d' ' -f1)"
h3="$(printf %s HW-PARITY-TEMPORARY | sha256sum | cut -d' ' -f1)"
sed "s/__HASH1__/$h1/; s/__HASH2__/$h2/; s/__HASH3__/$h3/" "$(dirname "$0")/seed.sql" > "$sql"
npx wrangler d1 execute DB --local --file "$sql" > /dev/null
