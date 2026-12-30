# The website's database: Cloudflare D1

The site moved from PlanetScale Postgres to the D1 database `hyperwhisper-web`
on 28 December 2026. Migrations live in `drizzle-d1/` and run on every deploy.

`DATABASE_MODE` in `wrangler.jsonc` (`src/db/backend.ts`) is `d1`. Set
`d1-readonly` to refuse every write, for example during a restore. The Postgres
modes remain for local development and the test suite only; production has no Postgres.

## What differs from Postgres

- No `BEGIN`, no row locks. The locked transactions in the credit ledger and the
  licence-key code have twins in `src/lib/d1/`, built on `batch()`, which is atomic.
- Money is stored as integer hundredths, times as epoch milliseconds, JSON as text.
- 100 bound parameters a statement, 50 bytes a `LIKE` pattern: use `inList` and
  `containsText` (`src/db/dialect.ts`).
- A row holds 2 MB. A blog article whose Markdown and HTML together pass that
  cannot be stored.
- Case-insensitive search (admin customer list) folds A to Z only, so `É` does not
  find `é`.
- `npm run test:d1` runs the database suites on a local D1; `test:d1:all` runs
  every test in that mode.

## Backups

Time Travel restores the whole database to any minute of the last 30 days:
`npx wrangler d1 time-travel restore hyperwhisper-web --timestamp=...`. It lives
inside Cloudflare. `npx wrangler d1 export hyperwhisper-web --remote --output=<file>`
gives a copy outside it, and blocks the database while it runs. That file holds
customer data: never commit it.

## Switching over and going back

The router change uses the existing D1 binding and schema. The deploy job
builds first, applies pending migrations from `drizzle-d1/`, then deploys the
Worker. Keep migrations compatible with the previous version. A Worker
rollback leaves D1 and its migration history in place. Follow the
[deployment runbook](../DEPLOY-CLOUDFLARE.md#switching-over-and-going-back).
