import { type FeatureFlag, isKnownFeatureFlag } from "./flags";

/**
 * FEATURE_FLAG_OVERRIDES: force flags on or off without touching PostHog.
 *
 * For local dev, tests and verify runs. A comma list of registry keys, each
 * one of:
 *
 *   key        on          !key       off
 *   key=on     on          key=off    off
 *   key=true   on          key=false  off
 *   key=1      on          key=0      off
 *
 * Whitespace around an entry is ignored. A key that is not in the registry,
 * or a value that is none of the above, is dropped with a warning; the rest of
 * the list still applies. The last mention of a key wins.
 *
 * REFUSED ON PRODUCTION. When `DEPLOY_ENV` is "production" (set in
 * `wrangler.jsonc` for the live Worker) the whole variable is ignored with a
 * warning, so a stray value in the production environment cannot flip a flag
 * for every visitor. `NODE_ENV` alone does not refuse it, because a local
 * `next build && next start` has `NODE_ENV=production` too.
 */

const ON: ReadonlySet<string> = new Set(["on", "true", "1"]);
const OFF: ReadonlySet<string> = new Set(["off", "false", "0"]);

export interface ParsedOverrides {
  values: Map<FeatureFlag, boolean>;
  /** Entries that were dropped, as written, for the warning. */
  rejected: string[];
}

/** Parse the override list. Pure, never throws. */
export function parseFeatureFlagOverrides(
  raw: string | undefined | null,
): ParsedOverrides {
  const values = new Map<FeatureFlag, boolean>();
  const rejected: string[] = [];

  if (!raw) return { values, rejected };

  for (const part of raw.split(",")) {
    const entry = part.trim();

    if (!entry) continue;

    let key: string;
    let value: boolean;

    if (entry.startsWith("!")) {
      key = entry.slice(1).trim();
      value = false;
    } else if (entry.includes("=")) {
      const [k = "", v = ""] = entry.split("=", 2);
      const word = v.trim().toLowerCase();

      key = k.trim();
      if (ON.has(word)) value = true;
      else if (OFF.has(word)) value = false;
      else {
        rejected.push(entry);
        continue;
      }
    } else {
      key = entry;
      value = true;
    }

    if (!isKnownFeatureFlag(key)) {
      rejected.push(entry);
      continue;
    }
    // Delete first so the map's order follows the last mention too.
    values.delete(key);
    values.set(key, value);
  }

  return { values, rejected };
}

/**
 * The overrides that apply on this deployment, or `null` for none. `warn` is
 * called for a refused or partly rejected list; the caller throttles it.
 */
export function resolveOverrides({
  raw,
  deployEnv,
  warn,
}: {
  raw: string | undefined;
  deployEnv: string | undefined;
  warn: (key: string, line: string) => void;
}): Map<FeatureFlag, boolean> | null {
  if (!raw || !raw.trim()) return null;

  if (deployEnv === "production") {
    warn(
      "overrides-refused",
      "[feature-flags] FEATURE_FLAG_OVERRIDES is set on production (DEPLOY_ENV=production) and is IGNORED. Remove it from the production environment; flags are rolled out in PostHog.",
    );

    return null;
  }

  const parsed = parseFeatureFlagOverrides(raw);

  if (parsed.rejected.length > 0) {
    warn(
      `overrides-rejected:${raw}`,
      `[feature-flags] FEATURE_FLAG_OVERRIDES: ignored ${parsed.rejected.length} entr${parsed.rejected.length === 1 ? "y" : "ies"} that name no registered flag or have no on/off value: ${parsed.rejected.join(", ")}`,
    );
  }

  return parsed.values.size > 0 ? parsed.values : null;
}
