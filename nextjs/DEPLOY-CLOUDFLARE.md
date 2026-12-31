# Deploying the website on Cloudflare Workers

React Router renders the website and Hono serves its APIs on the same Worker,
**`hyperwhisper-web-prod`**. Static files are served first. The production job
in `.github/workflows/nextjs-deploy.yml` runs on `main` for website and shared
type changes. Run `bash tools/check.sh` before merging. There are no PR previews.

| File | Role |
| --- | --- |
| `wrangler.jsonc` | Bindings, observability and cron triggers |
| `workers/app.ts` | Fetch, scheduled jobs and rollback-compatible Durable Objects |
| `workers/hono.ts` | Redirects, locale selection, HTTP routes, page fallback and headers |
| `workers/middleware/edge-cache.ts` | Public HTML and resource caching |
| `vite.config.mts` | Worker and browser builds, MDX and public environment values |
| `scripts/cf-build.mjs` | Route collisions, React Router build, output leak check |
| `public/_headers` | Static asset headers, appcast CORS and immutable hashed assets |
| `src/db/index.ts` | Per-request Drizzle client for the D1 binding |

## 1. Production setup

1. Keep the existing D1 database `hyperwhisper-web` bound as `DB`. The two
   custom domains are `www.hyperwhisper.com` and `hyperwhisper.com`.
   Keep `workers_dev` and preview URLs disabled.
2. Keep the existing Durable Object bindings and migration history. The
   exported classes are empty for this release. Retain the previous cache
   bucket during the rollback window.
3. **GitHub Actions** runs `npm ci`, `npm run validate-appcasts` and
   `npm run cf:build`. The local startup check profiles the dry-run bundle with
   disposable runtime values. Wrangler follows `.wrangler/deploy/config.json`
   to the generated `build/server/wrangler.json`. After the secret check,
   the job runs `npx wrangler d1 migrations apply DB --remote` and then
   `npx wrangler deploy`. Keep Workers Builds disconnected.

   The release workflows (`macos-release`, `windows-release`,
   `linux-release`) merge their appcast PR with `github.token`, and a push
   made with that token starts no other workflow. So each one runs
   `gh workflow run nextjs-deploy.yml` after the merge; without that, a
   release would never reach the live appcast.

   The build performs no prerender or database reads. Public pages use
   `caches.default` keyed by path and build ID. Static pages last one year,
   blog pages and the root sitemap 60 seconds, and latency and model selection
   one hour. A stale hit starts a background refresh. Failed refreshes leave
   the last good copy available for up to another day. A blog webhook evicts
   the local copies immediately. Other locations refresh after 60 seconds.

   **Build values** (set in the workflow; `NEXT_PUBLIC_*` are inlined into
   the browser bundle, so they must be public):

   | Name | Value |
   | --- | --- |
   | `NEXT_PUBLIC_ENVIRONMENT` | `production` |
   | `NEXT_PUBLIC_POSTHOG_KEY` | the public PostHog project key, from the `Production` environment |
   | `NEXT_PUBLIC_SITE_URL` | `https://www.hyperwhisper.com` |
   | `SENTRY_RELEASE` | the commit SHA |

   Runtime credentials are never passed to the build. The build scans all
   output for placeholder text and local binding files.

4. **Runtime secrets** (Infisical -> Cloudflare Workers sync, Worker
   `hyperwhisper-web-prod`). Scope the sync to the website's names only; the
   Production environment also holds large signing blobs
   (`DEVELOPER_ID_P12_BASE64`, `PROVISIONING_PROFILE_BASE64`,
   `GOOGLE_SERVICE_ACCOUNT_JSON`, ...) that exceed the 5 KB per-secret limit.
   - Required (validated at runtime by `src/env/server.mjs`):
     `BETTER_AUTH_URL`, `BETTER_AUTH_SECRET`, `STRIPE_SECRET_KEY`,
     `STRIPE_WEBHOOK_SECRET`, `CRON_SECRET`, `OUTRANK_WEBHOOK_TOKEN`.
   - Not secrets: email goes through the `EMAIL` (`send_email`) binding and
     rate limits through the `RATE_LIMIT_*` (`ratelimits`) bindings in
     `wrangler.jsonc`. Email Sending needs hyperwhisper.com onboarded under
     Compute > Email Service > Email Sending.
   - Optional: `HYPERWHISPER_INTERNAL_SECRET` (credits are charged only when it
     is set here and in HyperWhisper Cloud), `HYPERWHISPER_ADMIN_MCP_TOKEN`
     (section 7), `CREDIT_POOL_ID_SECRET`,
     `OUTRANK_WEBHOOK_SIGNING_SECRET`, `SUPPORT_EMAIL`,
     `HYPERWHISPER_CLOUD_URLS`, `SENTRY_DSN`, `SENTRY_ENVIRONMENT`,
     `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `GEMINI_API_KEY`, `GROQ_API_KEY`,
     `XAI_API_KEY`, `CEREBRAS_API_KEY`.
   - Not needed on the Worker: `DEV_BYPASS_KEY`.
   - Plain vars in `wrangler.jsonc`, not secrets: `DEPLOY_ENV=production`,
     `DATABASE_MODE=d1`.
5. **GitHub `Production` environment**, filled by the Infisical ->
   GitHub sync `prod-github-sync` (prod, path `/`). The deploy reads:
   - `CLOUDFLARE_API_TOKEN` with the existing Worker and D1 permissions
   - `CLOUDFLARE_ACCOUNT_ID`
   - `NEXT_PUBLIC_POSTHOG_KEY`

   Its deployment branches are restricted to `main`, so no other branch can
   read the deploy token.

## 2. Migrations

`nextjs-deploy.yml` applies `drizzle-d1/` on every deploy, after the build and
before the Worker is replaced (migrations that already ran are skipped, so a
deploy with none is a no-op). A failed build never touches the database; a
failed migration stops the deploy and the old Worker keeps serving. To recover, fix it on `main`,
or re-run the workflow.

Expand-first migrations (schema first, the code that needs it later) are
still the safer habit: the migration lands seconds before the new Worker, and
requests already in flight on the old Worker see the new schema.

## 3. Cron

`wrangler.jsonc` `triggers.crons` fires `workers/scheduled.ts`, which calls
the route in `config/cron-jobs.mjs` through Hono with
`Authorization: Bearer $CRON_SECRET` (UTC):

| Cron | Route |
| --- | --- |
| `17 4 * * *` | `/api/internal/latency/prune` |
| `37 4 * * *` | `/api/internal/sessions/prune` |
| `57 4 * * *` | `/api/internal/account-keys/fingerprints` |

A failed run throws, so it shows as an error in Workers Logs. Test locally with
`npx wrangler dev --local --test-scheduled --port 8791` and
`curl "http://localhost:8791/__scheduled?cron=17+4+*+*+*"`.

## 4. Local

Use Node 22.23+ in `nextjs/`. Supply local values in the ignored `.dev.vars`
using `.dev.vars.example` as a guide. Use a matching local Better Auth origin.

```sh
npm ci
npm run cf:build
npx wrangler d1 migrations apply DB --local
npx wrangler deploy --dry-run
node scripts/check-startup.mjs
node tests/http/run.mjs --app-dir . --port 8791
npx wrangler dev --local --test-scheduled --port 8791 --var BETTER_AUTH_URL:http://localhost:8791
```

## Switching over and going back

1. Obtain explicit owner approval for the live switch. Record the previous
   production version ID with `npx wrangler deployments list --name hyperwhisper-web-prod`.
   Confirm the local bundle fits the plan and active startup stays under one
   second. Check the full HTTP suite, page parity and browser flows first.
2. Merge through the usual production workflow. Watch the build, D1 migration
   and deploy steps in order. Keep the domains, secrets, cron schedule and
   bindings unchanged. No schema or Durable Object migration is part of this switch.
3. Check both domains, locale redirects, a docs article and Markdown twin,
   blog, latency, geo, appcasts, sign-in, session renewal, dashboard and
   checkout. Check errors and the three scheduled jobs in Workers Logs.
4. If a regression affects users, pause further releases and run
   `npx wrangler rollback <previous-version-id> --name hyperwhisper-web-prod`
   with the recorded ID. Verify the active version, repeat the smoke tests
   and check logs. Rollback restores Worker code and assets. It does not undo
   D1 writes or migrations. Revert the faulty change in source before the
   next production deploy.

## 6. Logs and status

```bash
npx wrangler deployments list --name hyperwhisper-web-prod
npx wrangler tail hyperwhisper-web-prod --status error --format pretty   # streams; Ctrl-C to stop
```

Past logs: Workers & Pages -> `hyperwhisper-web-prod` -> Logs (observability is on).

### Optional website log export to Axiom

The standalone tail Worker is disconnected by default. It sends one row per
console entry with the time, severity and a fixed category. Known failures
also include a fixed event name and, when recognized, a database error kind
and code. It drops raw console text, exceptions and request data.
Leave raw Logpush and other drains off.

1. Before enabling, decide which website environments to attach, review the
   volume, retention and privacy disclosure, and approve the destination.
2. Create a separate website dataset in Axiom. Configure an Infisical sync
   for the tail Worker alone with `AXIOM_DATASET` and an ingest-only
   `AXIOM_TOKEN` scoped to that dataset. Without both, the tail sends nothing.
3. From `nextjs/`, deploy the consumer with
   `npx wrangler deploy --config wrangler.axiom-tail.jsonc`. Confirm the sync.
4. Only after approval, add
   `"tail_consumers": [{ "service": "website-axiom-tail" }]` to the approved
   producer's Wrangler configuration and redeploy that producer. The website
   uses the top level of `wrangler.jsonc` for production.
5. After a console entry, substitute the dataset name in
   `['DATASET'] | where _time > ago(1h) | summarize n=count(), last=max(_time) by level, category`.
   Confirm a recent row and check the column list for unexpected fields.

To stop export, remove the consumer binding and redeploy the producer.
Leave stored events intact.

## 7. Admin MCP endpoint

`POST /api/mcp/admin` is a stateless MCP server (Streamable HTTP, JSON replies,
no SSE) for an agent gateway, so an agent can look a customer up and add
HyperWhisper Cloud credits instead of an operator using the admin Customers
page. Code: `src/server/http/api/mcp/admin/route.ts` and `server/admin-mcp/`.

- Auth: `Authorization: Bearer <HYPERWHISPER_ADMIN_MCP_TOKEN>`, compared
  timing-safe. The token is its own secret (at least 32 characters), set in
  Infisical like every other runtime secret. Unset or empty, every request is
  401. GET and DELETE are 405 once authenticated.
- Tools:
  - `find_customer` (read-only): `email` or `licenseKey`; returns the account's
    licenses, pooled credit balance, total spend (the Customers page's figure:
    net Stripe charges for license purchases and credit packs, less refunds)
    with its charges, and credit grants (newest 200 per account).
  - `add_credits`: `licenseKey`, `credits` (1 to 30,000; 1,000 credits = $1),
    `reason`, `idempotencyKey`. Grants an `admin_manual` lot to the key's
    owning account. A retry with the same `idempotencyKey` returns
    `duplicate` and grants nothing.
  - `add_credits_large`: the same for 30,001 to 1,000,000 credits. Annotated
    `destructiveHint: true`, so a gateway that holds destructive tools for
    approval puts a person in front of every grant over $30.
  - `create_temporary_key`: `reason`. A working Account Key for one test of the
    real product: 1 hour, 500 credits, at most 10 in 24 hours, on its own
    `@test.hyperwhisper.invalid` account (`src/lib/temporary-keys.ts`).
  - `revoke_temporary_key`: `id`. Switches such a key off early; refuses any other.
- Refunded or revoked keys are refused. Every grant attempt writes one
  `admin.mcp.add_credits` JSON line to Workers Logs (ids, amount, source id,
  the reason with emails, keys and long tokens masked plus its length, new
  balance; never the token, a raw reason, a key or an email).
