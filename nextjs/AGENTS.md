# Website

React Router 8 renders pages. Hono handles APIs and middleware in the same
Cloudflare Worker. Use Node 22.23+ and `npm ci` with the committed lockfile.

- Register pages in `app/routes/<area>/routes.ts`. Check the session and access
  in each portal loader with `getPortalSession(request)`. Each loader can be
  called independently. Send only fields the view displays.
- Mount HTTP routes under `src/server/http/`. Keep native app contracts,
  redirects, webhook raw bodies, Better Auth and MCP on their existing URLs.
- Screen calls live under `/api/app/<group>`. Chain the Hono handlers with an
  explicit access policy, same-origin checks for writes and Zod input validation.
  Export one type per group and use its client in `src/lib/api/`.
- Only `workers/` imports Cloudflare runtime modules. Use the request scope for
  bindings and deferred work. Only path-dependent public pages may be cached.

<important if="you are changing the database schema or writing/running migrations">

1. Edit table definitions in `nextjs/src/db/schema/` (split by domain: `auth.ts`, `license-keys.ts`, `blog-posts.ts`, etc.)
2. Generate migration: `npm run db:generate`
3. Apply locally: `npm run db:migrate` (runs `tsx src/db/migrate.ts`)
4. For custom SQL (triggers, functions): create a manual SQL file in `nextjs/drizzle/`
5. Make the same change in the D1 twin, `src/db/d1/schema.ts`, and run `npm run db:generate:d1`. A write that needs a lock or a transaction needs a twin in `src/lib/d1/` too (`docs/d1-cutover.md`)

NEVER apply migrations to the remote server. Prompt the user to do this manually.
</important>

## Verification

Run `npm run typecheck`, `npm run lint`, `npm test`, `npm run test:d1` and
`npm run cf:build`. Use `node tests/http/run.mjs --app-dir . --port 8791` with
a free port for the built Worker contracts. Use `bash tools/check.sh` from the
repository root before pushing.

## Translation

The locale list in `src/i18n/locale-codes.mjs` also drives redirects. Use
`use-intl` in views and `src/i18n/server.ts` in loaders. The locale layout
loads `messages/` and sets UTC. Follow `messages/AGENTS.md` for JSON changes.

## Switching over and going back

Follow the [runbook](DEPLOY-CLOUDFLARE.md#switching-over-and-going-back).
Keep both Durable Objects and the D1 schema compatible with rollback.

<important if="you are putting a change behind a feature flag, or reading a PostHog flag on the server">

Read `FEATURE-FLAGS.md`: add a registry entry in `src/lib/feature-flags/flags.ts` (owner, date, purpose, removal plan), read it with `isFeatureEnabled` from `src/lib/feature-flags/server.ts`, keep the OFF path as the old behaviour, and test both paths with `FEATURE_FLAG_OVERRIDES`.
</important>
