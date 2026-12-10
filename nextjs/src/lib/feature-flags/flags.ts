/**
 * THE FEATURE-FLAG REGISTRY. Every flag the website reads is named here, once.
 *
 * The value is the flag's key in PostHog, character for character.
 * `isFeatureEnabled` (`./server.ts`) and `FEATURE_FLAG_OVERRIDES`
 * (`./overrides.ts`) take that key, and a key that is not in this object
 * answers `false` with a warning, so a typo can never turn a flag on.
 *
 * A NEW FLAG IS OFF. Adding an entry here does not create the PostHog flag;
 * until the flag exists in PostHog and is rolled out, it answers `false`.
 *
 * NOT A SECURITY BOUNDARY. A flag is a rollout switch. Never gate access,
 * entitlements, billing or anything secret on a flag alone.
 *
 * Each entry carries a comment: owner (which agent or thread), date added,
 * purpose, and the removal plan (delete the entry and the OFF branch once the
 * flag has been at 100% for about 7 days). How-to: `nextjs/FEATURE-FLAGS.md`.
 */
export const FEATURE_FLAGS = {
  // EXAMPLE ONLY, NOT A REAL FLAG. It keeps the `FeatureFlag` type from being
  // `never` while the registry has no real flag, and the tests use it. No code
  // path reads it and no PostHog flag has this key, so it is always `false`
  // outside an override. Delete it when the first real flag lands.
  // Owner: Percy. Added: 2026-12-10. Purpose: typing and tests.
  example: "example-flag-do-not-use",
} as const;

/** A flag key that is in the registry. */
export type FeatureFlag = (typeof FEATURE_FLAGS)[keyof typeof FEATURE_FLAGS];

const KNOWN_FLAGS: ReadonlySet<string> = new Set<string>(
  Object.values(FEATURE_FLAGS),
);

/** Is `key` a flag in the registry? A runtime check for untyped input. */
export function isKnownFeatureFlag(key: unknown): key is FeatureFlag {
  return typeof key === "string" && KNOWN_FLAGS.has(key);
}
