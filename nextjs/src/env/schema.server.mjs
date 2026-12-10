// @ts-check
/**
 * SERVER-ONLY. The server env schema: the names of every server secret and the
 * format rule for each. Import it from `server.mjs` alone. A client module that
 * imports it publishes this whole list in the browser bundle, and brings the
 * zod runtime with it (#917). The client schema lives in `schema.client.mjs`.
 */
import { z } from "zod";

/**
 * Specify your server-side environment variables schema here.
 * This way you can ensure the app isn't built with invalid env vars.
 */
export const serverSchema = z.object({
  NODE_ENV: z.enum(["development", "test", "production"]),

  // Postgres connection string for the Drizzle client (src/db/index.ts).
  // Optional: on Cloudflare Workers the client uses the HYPERDRIVE binding
  // instead, and the build has no database (#682). It is still read by
  // db:migrate (GitHub Actions), local dev and tests. Unset, the client throws
  // "PLANETSCALE_DATABASE_URL is not set" on its first query instead.
  PLANETSCALE_DATABASE_URL: z.string().url().optional(),

  // Better Auth's public origin (src/lib/auth.ts). Required: a wrong or missing
  // value breaks sign-in links and signs users out in silence.
  BETTER_AUTH_URL: z.string().url(),

  // Support address shown in the download welcome email
  // (server/api/routers/download.ts). Unset, that code uses its own default.
  SUPPORT_EMAIL: z.string().email().optional(),

  // Stripe
  STRIPE_SECRET_KEY: z.string().startsWith("sk_"),
  STRIPE_WEBHOOK_SECRET: z.string().startsWith("whsec_"),

  // Shared secret for internal license endpoints (Agentic Coding School calls
  // /api/internal/grant-license and /api/internal/licenses-for-email with it)
  HYPERWHISPER_INTERNAL_SECRET: z.string().optional(),

  // Bearer token for the admin MCP endpoint (app/api/mcp/admin/route.ts), the
  // agent-gateway door to customer lookups and credit grants. Its own secret,
  // never HYPERWHISPER_INTERNAL_SECRET. Optional: unset (or empty, so a blank
  // Infisical entry does not fail validation), the endpoint answers 401 to
  // everything. At least 32 characters: it can grant credits.
  HYPERWHISPER_ADMIN_MCP_TOKEN: z
    .union([z.string().min(32), z.literal("")])
    .optional(),

  // Comma-separated base URLs of the HyperWhisper Cloud apps whose licence
  // cache an Account Key rotation purges (lib/services/cloud-license-cache.ts,
  // sent with HYPERWHISPER_INTERNAL_SECRET). Not a secret. Unset: production
  // and staging on the production deployment (DEPLOY_ENV=production, set in wrangler.jsonc), none
  // anywhere else. Empty: no purge (the old key's cached verdict then expires
  // on its own within the cloud's 1-hour TTL).
  HYPERWHISPER_CLOUD_URLS: z.string().optional(),

  // HMAC key for `credit_pool_id` (src/lib/credit-pool-id.ts, #2026): the
  // opaque per-user id the licence routes hand HyperWhisper Cloud so it counts
  // credit holds per user, not per key. Optional so the site deploys before the
  // secret exists; unset, the field is omitted and the cloud holds per key.
  // At least 32 characters: it is the only thing between the id and the user id.
  // An empty value is accepted and means unset, as `creditPoolIdFor` reads it
  // (a blank Infisical entry must not fail validation).
  CREDIT_POOL_ID_SECRET: z.union([z.string().min(32), z.literal("")]).optional(),

  // Cron bearer token. The Worker's scheduled() handler (worker.ts) sends
  // `Authorization: Bearer $CRON_SECRET` to the jobs in config/cron-jobs.mjs
  // (/api/internal/latency/prune, /api/internal/sessions/prune), which accept
  // it alongside the internal secret. Required, not optional: unset, the
  // nightly prune 401s in silence, rows never expire, and the 1-year retention
  // data-privacy.mdx promises publicly stops being true. On Workers the build
  // skips validation (no runtime secrets exist there), so this check fails
  // loudly at runtime instead, on the first request.
  // `.min(1)` because an empty string would satisfy a bare z.string() and
  // authorize nothing.
  CRON_SECRET: z.string().min(1),

  // Provider model inventory endpoint (/models and /api/internal/models)
  OPENAI_API_KEY: z.string().optional(),
  ANTHROPIC_API_KEY: z.string().optional(),
  GEMINI_API_KEY: z.string().optional(),
  GROQ_API_KEY: z.string().optional(),
  XAI_API_KEY: z.string().optional(),
  CEREBRAS_API_KEY: z.string().optional(),

  // Dev bypass key for local development (skips license validation)
  DEV_BYPASS_KEY: z.string().optional(),

  // Outrank blog publishing webhook (POST /api/webhooks/add-blog-post).
  // OUTRANK_WEBHOOK_TOKEN is the operative auth: Outrank itself can only send a
  // static bearer token (no payload signing), so it must be treated as a
  // long-lived shared secret — keep it secret and rotate it on suspicion of
  // leak. OUTRANK_WEBHOOK_SIGNING_SECRET enables the optional HMAC path for a
  // signing-capable proxy in front of the webhook; when unset the bearer token
  // is the only auth (this is the permanent, expected state for direct Outrank
  // deliveries).
  OUTRANK_WEBHOOK_TOKEN: z.string().min(1),
  OUTRANK_WEBHOOK_SIGNING_SECRET: z.string().optional(),

  // Force feature flags on or off without PostHog (src/lib/feature-flags,
  // FEATURE-FLAGS.md), e.g. `example-flag-do-not-use,!other-flag`. Not a
  // secret. For local dev and verify runs: IGNORED with a warning on the
  // production deployment (DEPLOY_ENV=production, set in wrangler.jsonc).
  FEATURE_FLAG_OVERRIDES: z.string().optional(),
});

/**
 * You can't destruct `process.env` as a regular object in the Next.js
 * middleware, so you have to do it manually here.
 * @type {{ [k in keyof z.input<typeof serverSchema>]: string | undefined }}
 */
export const serverEnv = {
  NODE_ENV: process.env.NODE_ENV,

  // Database, auth origin, support address (see the schema above)
  PLANETSCALE_DATABASE_URL: process.env.PLANETSCALE_DATABASE_URL,
  BETTER_AUTH_URL: process.env.BETTER_AUTH_URL,
  SUPPORT_EMAIL: process.env.SUPPORT_EMAIL,

  // Stripe
  STRIPE_SECRET_KEY: process.env.STRIPE_SECRET_KEY,
  STRIPE_WEBHOOK_SECRET: process.env.STRIPE_WEBHOOK_SECRET,

  // Shared secret for internal license endpoints (Agentic Coding School calls
  // /api/internal/grant-license and /api/internal/licenses-for-email with it)
  HYPERWHISPER_INTERNAL_SECRET: process.env.HYPERWHISPER_INTERNAL_SECRET,
  HYPERWHISPER_CLOUD_URLS: process.env.HYPERWHISPER_CLOUD_URLS,

  // Admin MCP endpoint bearer token (see the schema above)
  HYPERWHISPER_ADMIN_MCP_TOKEN: process.env.HYPERWHISPER_ADMIN_MCP_TOKEN,

  // HMAC key for `credit_pool_id` (see the schema above)
  CREDIT_POOL_ID_SECRET: process.env.CREDIT_POOL_ID_SECRET,

  // Cron bearer token (see the schema above)
  CRON_SECRET: process.env.CRON_SECRET,

  // Provider model inventory endpoint (/models and /api/internal/models)
  OPENAI_API_KEY: process.env.OPENAI_API_KEY,
  ANTHROPIC_API_KEY: process.env.ANTHROPIC_API_KEY,
  GEMINI_API_KEY: process.env.GEMINI_API_KEY,
  GROQ_API_KEY: process.env.GROQ_API_KEY,
  XAI_API_KEY: process.env.XAI_API_KEY,
  CEREBRAS_API_KEY: process.env.CEREBRAS_API_KEY,

  // Dev bypass key for local development (skips license validation)
  DEV_BYPASS_KEY: process.env.DEV_BYPASS_KEY,

  // Outrank blog publishing webhook (POST /api/webhooks/add-blog-post)
  OUTRANK_WEBHOOK_TOKEN: process.env.OUTRANK_WEBHOOK_TOKEN,
  OUTRANK_WEBHOOK_SIGNING_SECRET: process.env.OUTRANK_WEBHOOK_SIGNING_SECRET,

  // Feature-flag overrides, refused on production (see the schema above)
  FEATURE_FLAG_OVERRIDES: process.env.FEATURE_FLAG_OVERRIDES,
};
