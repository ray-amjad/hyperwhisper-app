# Moving the database from PlanetScale to Cloudflare D1

Status: done on 28 December 2026. The site runs on D1 (`DATABASE_MODE` = `d1`).
PlanetScale is frozen at the moment of the move and kept only for "The way back".
Never set `postgres` without the copy back: every charge and key since is on D1.

## The switch

`DATABASE_MODE` in `wrangler.jsonc`, read by `src/db/backend.ts`:

| Mode | Reads | Writes |
|---|---|---|
| `postgres` (default) | PlanetScale | PlanetScale |
| `postgres-readonly` | PlanetScale | refused |
| `d1` | D1 | D1 |
| `d1-readonly` | D1 | refused |

Change it with a commit and a normal deploy. Changing the variable through the
Cloudflare settings API did not take effect in the rehearsal, so do not rely on it.

## What differs on D1

- No `BEGIN`, no row locks. The locked transactions in the credit ledger and the
  licence-key code have twins in `src/lib/d1/`, built on `batch()`, which is atomic.
- Money is stored as integer hundredths, times as epoch milliseconds, JSON as text.
- 100 bound parameters a statement, 50 bytes a `LIKE` pattern: use `inList` and
  `containsText` (`src/db/dialect.ts`).
- A row holds 2 MB. A blog article whose Markdown and HTML together pass that
  cannot be stored (the largest today copies without trouble).
- Case-insensitive search (admin customer list) folds A to Z only, so `É` does not
  find `é`.
- One primary, no standby replicas of ours to fail over to.
- `npm run test:d1` runs the database suites on a local D1; `test:d1:all` runs
  every test in that mode.

## Before the day (customers see nothing)

1. Create the production database `hyperwhisper-web` with location hint `enam`.
2. Give the deploy token `CLOUDFLARE_API_TOKEN` the permission "D1: Edit".
3. Uncomment `d1_databases` in `wrangler.jsonc` with the new id. Mode stays
   `postgres`. The deploy creates the tables (`drizzle-d1/`).
4. Run the copy and the comparison once into it as a rehearsal.
5. Point anything that reads PlanetScale directly (reports, dashboards) at D1,
   ready to switch.

## The move

Pick a quiet hour (01:00 to 08:00 UTC).

1. Deploy `postgres-readonly`. Check that a write is refused, then wait one more
   minute so that requests already running on the old version finish.
2. `scripts/d1-copy/build.ts empty`, then `copy`, then `compare`. Each prints a
   program for the tool gateway, which holds both databases' credentials.
3. `compare` must report 0 missing, 0 extra, 0 changed and 0 different totals for
   all tables. Anything else: deploy `postgres`, and stop.
4. Deploy `d1`.
5. Check a key validation, a charge, a sign-in, the dashboard and the error log.

While writes are paused: transcription and key checks keep answering; credit
charges are refused and not retried, so that use is free; sign-in, new keys and
key changes fail; Stripe webhooks fail and Stripe sends them again.

## The way back

- Before step 4: deploy `postgres`. Nothing is lost.
- After step 4: deploy `d1-readonly`, run the `d1-copy-back` workflow (it checks that
  the live site refuses writes, then replaces
  the Postgres rows with D1's in one transaction, so a failure leaves Postgres as
  it was), then deploy `postgres`.

Keep PlanetScale until the way back is no longer wanted, and make no schema
change in that time that only one of the two databases gets.

## Backups on D1

Time Travel restores the whole database to any minute of the last 30 days on the
paid plan: `wrangler d1 time-travel restore hyperwhisper-web --timestamp=...`.
It lives inside Cloudflare. `wrangler d1 export` gives a copy outside it, and
blocks the database while it runs.

## Afterwards

Once PlanetScale is cancelled: remove the Postgres schema, `drizzle/`, the
Hyperdrive binding, `PLANETSCALE_DATABASE_URL`, `src/db/backend.ts`, the copy
scripts and the `d1-copy-back` workflow.
