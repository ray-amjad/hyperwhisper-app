import "server-only";

import type { FeatureFlag } from "./flags";

import { env } from "@env/server.mjs";

import {
  createFeatureFlagEvaluator,
  type FeatureFlagSubject,
} from "./evaluator";

export type { FeatureFlagSubject } from "./evaluator";
export { FEATURE_FLAGS, type FeatureFlag } from "./flags";

/**
 * PostHog's API host for the US region, the same default posthog-js uses in
 * `src/lib/posthog-client.ts`. The real API host, not a browser proxy: the
 * Worker reaches PostHog directly.
 */
const DEFAULT_POSTHOG_HOST = "https://us.i.posthog.com";

const evaluator = createFeatureFlagEvaluator({
  env: () => ({
    apiKey: env.NEXT_PUBLIC_POSTHOG_KEY,
    host: env.NEXT_PUBLIC_POSTHOG_HOST ?? DEFAULT_POSTHOG_HOST,
    overrides: env.FEATURE_FLAG_OVERRIDES,
    // A Worker var (wrangler.jsonc), read the way cloud-license-cache.ts and
    // sentry.server.config.ts read it.
    deployEnv: process.env.DEPLOY_ENV,
  }),
});

/**
 * Is `flag` on for this subject? SERVER ONLY. Fail closed: `false` on any
 * error, a missing key, an empty subject, an unknown flag, a variant value or
 * a 1.5 s timeout. Never rejects. `FEATURE_FLAG_OVERRIDES` wins over PostHog
 * (not on production). How-to: `nextjs/FEATURE-FLAGS.md`.
 */
export function isFeatureEnabled(
  flag: FeatureFlag,
  subject: FeatureFlagSubject | null | undefined,
): Promise<boolean> {
  return evaluator.isFeatureEnabled(flag, subject);
}
