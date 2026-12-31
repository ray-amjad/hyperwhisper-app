# Feature flags (website)

A risky change to the website ships behind a feature flag: it merges OFF, is
switched on in PostHog, and is rolled out in steps. This page is how an agent
does that. The code is `src/lib/feature-flags/`.

## Put a feature behind a flag

1. **Add a registry entry** in `src/lib/feature-flags/flags.ts`. The value is
   the PostHog flag key. Give it a comment with the owner (which agent or
   thread), the date added, the purpose, and the removal plan:

   ```ts
   // Owner: <agent / thread>. Added: 2026-12-10. Purpose: <what ON does; OFF is
   // the old behaviour>. Delete (with the OFF branch in <file>) once it has
   // been at 100% for 7 days.
   newCheckoutCopy: "new-checkout-copy",
   ```

   The `example` entry is EXAMPLE ONLY. No code reads it; delete it when the
   first real flag lands.

2. **Read it on the server** with `isFeatureEnabled`:

   ```ts
   import { FEATURE_FLAGS, isFeatureEnabled } from "@/src/lib/feature-flags/server";

   const on = await isFeatureEnabled(FEATURE_FLAGS.newCheckoutCopy, { distinctId });
   if (on) {
     // the new path
   } else {
     // the OLD behaviour, unchanged
   }
   ```

   The OFF path is the old behaviour. `isFeatureEnabled` never throws and
   answers `false` on any doubt (no PostHog key, PostHog down or slower than
   1.5 s, an unknown flag, an empty subject, a multivariate variant), so OFF
   must always be safe. It is server only (a loader or Hono handler).

3. **Test both paths** with `FEATURE_FLAG_OVERRIDES`, locally or in a verify
   run (see below). Unit-test the new path and the old one.

## Which distinct id

A percentage rollout buckets by distinct id, so the server must pass the id
posthog-js uses for the same browser, or the server and the browser can
disagree. This site never calls `posthog.identify()`
(`src/lib/posthog-client.ts`), so the browser's id is posthog-js's anonymous
id. It is stored in the `ph_<project key>_posthog` cookie, a URL-encoded JSON
value whose `distinct_id` field is the id. Read that cookie from the request
and pass its `distinct_id`. No cookie yet (a first visit before PostHog
loaded, or an ad-blocker) means no subject, and the flag answers `false`.

A flag that only the server reads and no browser code ever sees may use
another stable id (for example the signed-in user's id), as long as every
read of that flag uses the same one.

## Force a flag on or off: FEATURE_FLAG_OVERRIDES

A comma list of registry keys, checked before PostHog:

| Entry | Means |
|---|---|
| `key`, `key=on`, `key=true`, `key=1` | on |
| `!key`, `key=off`, `key=false`, `key=0` | off |

Unknown keys and values are dropped with a warning; the last mention of a key
wins. Example: `FEATURE_FLAG_OVERRIDES=example-flag-do-not-use npm run dev`.

It is **ignored on production**: the live Worker sets `DEPLOY_ENV=production`
in `wrangler.jsonc`, and there the variable is refused with a warning. That
also means `npm run preview` (the Worker in workerd, which reads the same
`wrangler.jsonc`) refuses it; for a local preview with overrides, pass
`--var DEPLOY_ENV:development` to `wrangler dev --local`.

## Rolling out

- `percy flag` (being built in the dream-team toolkit) creates the PostHog flag
  and steps the rollout. Create the flag as a boolean flag (a multivariate
  variant reads as OFF here).
- An agent may pause or switch off only its OWN flag (the owner in the registry
  comment), never another agent's.
- Once the flag has been at 100% for about 7 days, remove it: delete the
  registry entry, the OFF branch and the check, in one PR.

## A flag is not a security boundary

A flag is a rollout switch, nothing more. Never gate access, entitlements,
billing or anything secret on a flag alone; the existing auth and entitlement
checks still decide who may do what.

## How it works

- Remote evaluation: one `POST https://us.i.posthog.com/flags?v=2` (or
  `NEXT_PUBLIC_POSTHOG_HOST` when set) with the public project key
  `NEXT_PUBLIC_POSTHOG_KEY`. No secret and no posthog-node. It sends no
  capture events.
- The request says it is a server: `User-Agent: posthog-node/5.0.0
  (hyperwhisper-feature-flags)` and no Origin or Referer. PostHog picks a
  flag's evaluation runtime from these headers, and an unknown runtime gets
  only flags with no runtime restriction, so a flag set to the "server"
  runtime would otherwise answer false for everyone
  ([PostHog docs](https://posthog.com/docs/feature-flags/adding-feature-flag-code)).
- One answer holds every flag for one subject, so answers are cached per
  isolate for 30 s, keyed by distinct id plus `personProperties` (key order
  does not matter; at most 500 keys, oldest evicted first), and concurrent
  asks with one key share one request. A different set of properties for the
  same id is a separate lookup, so an ask with `{ email }` is never answered
  from an earlier ask without it. A failure is remembered as "all off" for
  5 s.
- Warnings use `console.warn`, throttled, never `console.error`.
