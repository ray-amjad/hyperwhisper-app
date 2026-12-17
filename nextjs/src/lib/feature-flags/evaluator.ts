import { type FeatureFlag, isKnownFeatureFlag } from "./flags";
import { resolveOverrides } from "./overrides";

/**
 * The flag evaluator behind `isFeatureEnabled` (`./server.ts`), with every
 * input injected so the tests need no env, network or clock.
 *
 * REMOTE EVALUATION. One `POST <host>/flags?v=2` with the project's public
 * key (`phc_…`, the same one posthog-js uses) answers every flag for one
 * subject. No personal API key, no posthog-node, and no capture event
 * (`$feature_flag_called` is a client-library event; this sends none).
 *
 * FAIL CLOSED, NEVER REJECTS. A missing key, an empty subject, a flag that is
 * not in the registry, a network error, a non-2xx answer, a body that is not
 * the expected JSON, a multivariate variant, or no answer within
 * `timeoutMs` (1.5 s): all answer `false`.
 *
 * CACHE. Per isolate, keyed by distinct id plus the person properties (keys
 * sorted, see `cacheKey`), because the properties change the answer (a rollout
 * by email). For `cacheTtlMs` (30 s). At most `maxEntries` keys; the oldest is
 * evicted first. Concurrent asks with one key share one request. A failed request is remembered as "every flag
 * off" for `failureTtlMs` (5 s), so a PostHog outage costs one wait per
 * subject per 5 s rather than 1.5 s on every request.
 *
 * SERVER RUNTIME. PostHog's `/flags` sorts a caller into a "server" or
 * "client" evaluation runtime by its User-Agent (and by browser-only headers
 * such as Origin, Referer and Sec-Fetch-*). An unknown runtime gets only the
 * flags with no runtime restriction, so a flag limited to "server" would
 * answer false for everyone. A server-style User-Agent forces server
 * detection: https://posthog.com/docs/feature-flags/adding-feature-flag-code
 * So the request sends `FLAGS_USER_AGENT` and no Origin or Referer.
 */

export interface FeatureFlagSubject {
  /**
   * The PostHog distinct id. It must be the id posthog-js uses for the same
   * browser, or a percentage rollout buckets the server and the browser
   * differently. See `nextjs/FEATURE-FLAGS.md`, "Which distinct id".
   */
  distinctId: string;
  /** Person properties a flag condition may match on, e.g. `{ email }`. */
  personProperties?: Record<string, string>;
}

export interface EvaluatorEnv {
  /** The PostHog project key (`phc_…`). Unset: every flag is off. */
  apiKey: string | undefined;
  /** PostHog's API host, e.g. `https://us.i.posthog.com`. */
  host: string;
  /** The raw `FEATURE_FLAG_OVERRIDES` value. */
  overrides: string | undefined;
  /** `DEPLOY_ENV`; "production" refuses the overrides. */
  deployEnv: string | undefined;
}

export interface EvaluatorOptions {
  /** Read on every ask, so a changed env is seen. */
  env: () => EvaluatorEnv;
  fetch?: typeof fetch;
  now?: () => number;
  warn?: (line: string) => void;
  timeoutMs?: number;
  cacheTtlMs?: number;
  failureTtlMs?: number;
  maxEntries?: number;
  /** One warning per key per window, so a dead host does not spam the log. */
  warnEveryMs?: number;
}

export const FLAGS_TIMEOUT_MS = 1_500;
export const FLAGS_CACHE_TTL_MS = 30_000;
export const FLAGS_FAILURE_TTL_MS = 5_000;
export const FLAGS_CACHE_MAX_ENTRIES = 500;
const WARN_EVERY_MS = 10 * 60 * 1000;

/**
 * `posthog-node/<version>` matches PostHog's server pattern (the version token
 * is required); the suffix says who really sent the request.
 */
export const FLAGS_USER_AGENT =
  "posthog-node/5.0.0 (hyperwhisper-feature-flags)";

/**
 * The cache and in-flight key: the distinct id plus the person properties in
 * key order, so `{ a, b }` and `{ b, a }` share an entry and a different
 * property set gets its own. JSON keeps any character in a value unambiguous.
 */
export function cacheKey(subject: FeatureFlagSubject): string {
  const properties = Object.entries(subject.personProperties ?? {}).sort(
    ([a], [b]) => (a < b ? -1 : a > b ? 1 : 0),
  );

  return JSON.stringify([subject.distinctId, properties]);
}

/** Flag key -> on. Only a flag present, enabled and without a variant is on. */
type FlagValues = Readonly<Record<string, boolean>>;

interface CacheEntry {
  values: FlagValues;
  expiresAt: number;
}

const NO_FLAGS: FlagValues = Object.freeze({});

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/**
 * Read a `/flags?v=2` body. `null` when it is not that shape. A flag is on
 * only when `enabled === true` and it has no variant: a multivariate flag's
 * variant (and an experiment holdout's) is off, because the helper is boolean.
 */
export function parseFlagsResponse(
  body: unknown,
): { values: FlagValues; partial: boolean } | null {
  if (!isRecord(body) || !isRecord(body.flags)) return null;

  const values: Record<string, boolean> = {};
  const flags = body.flags;

  for (const key of Object.keys(flags)) {
    const entry = flags[key];

    values[key] =
      isRecord(entry) &&
      entry.enabled === true &&
      (entry.variant === undefined || entry.variant === null);
  }

  return { values, partial: body.errorsWhileComputingFlags === true };
}

export function createFeatureFlagEvaluator(options: EvaluatorOptions) {
  const now = options.now ?? Date.now;
  const timeoutMs = options.timeoutMs ?? FLAGS_TIMEOUT_MS;
  const cacheTtlMs = options.cacheTtlMs ?? FLAGS_CACHE_TTL_MS;
  const failureTtlMs = options.failureTtlMs ?? FLAGS_FAILURE_TTL_MS;
  const maxEntries = options.maxEntries ?? FLAGS_CACHE_MAX_ENTRIES;
  const warnEveryMs = options.warnEveryMs ?? WARN_EVERY_MS;
  // console.warn, never console.error: a server console.error can become a
  // Sentry event, and a flag that fails closed is not a fault in a request.
  // eslint-disable-next-line no-console
  const emit = options.warn ?? ((line: string) => console.warn(line));

  const cache = new Map<string, CacheEntry>();
  const inFlight = new Map<string, Promise<FlagValues>>();
  const lastWarnedAt = new Map<string, number>();

  function warn(key: string, line: string): void {
    const t = now();
    const last = lastWarnedAt.get(key);

    if (last !== undefined && t - last < warnEveryMs) return;
    lastWarnedAt.set(key, t);
    emit(line);
  }

  function remember(key: string, values: FlagValues, ttl: number) {
    cache.delete(key);
    cache.set(key, { values, expiresAt: now() + ttl });
    while (cache.size > maxEntries) {
      // A Map iterates in insertion order: the first key is the oldest write.
      const oldest = cache.keys().next();

      if (oldest.done) break;
      cache.delete(oldest.value);
    }
  }

  async function request(
    env: EvaluatorEnv,
    apiKey: string,
    subject: FeatureFlagSubject,
  ): Promise<{ values: FlagValues; ttl: number }> {
    const fetchImpl = options.fetch ?? fetch;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    const deadline = new Promise<"timeout">((resolve) => {
      timer = setTimeout(() => {
        controller.abort();
        resolve("timeout");
      }, timeoutMs);
    });

    const call = async (): Promise<unknown> => {
      const response = await fetchImpl(
        `${env.host.replace(/\/+$/, "")}/flags?v=2`,
        {
          method: "POST",
          // Server runtime: see "SERVER RUNTIME" above. No Origin or Referer.
          headers: {
            "Content-Type": "application/json",
            "User-Agent": FLAGS_USER_AGENT,
          },
          body: JSON.stringify({
            api_key: apiKey,
            distinct_id: subject.distinctId,
            person_properties: subject.personProperties ?? {},
          }),
          signal: controller.signal,
        },
      );

      if (!response.ok) throw new Error(`HTTP ${response.status}`);

      return response.json();
    };

    try {
      // The race bounds the wait even if a fetch ignores its signal.
      const body = await Promise.race([call(), deadline]);

      if (body === "timeout") {
        warn(
          "timeout",
          `[feature-flags] PostHog /flags did not answer within ${timeoutMs} ms; flags answer false.`,
        );

        return { values: NO_FLAGS, ttl: failureTtlMs };
      }

      const parsed = parseFlagsResponse(body);

      if (!parsed) {
        warn(
          "bad-body",
          "[feature-flags] PostHog /flags answered an unexpected body; flags answer false.",
        );

        return { values: NO_FLAGS, ttl: failureTtlMs };
      }

      // Some flags could not be computed: use what came back (a missing flag
      // is off) but ask again soon.
      return {
        values: parsed.values,
        ttl: parsed.partial ? failureTtlMs : cacheTtlMs,
      };
    } catch (err) {
      warn(
        "fetch-failed",
        `[feature-flags] PostHog /flags failed (${err instanceof Error ? err.message : String(err)}); flags answer false.`,
      );

      return { values: NO_FLAGS, ttl: failureTtlMs };
    } finally {
      clearTimeout(timer);
    }
  }

  async function flagsFor(
    env: EvaluatorEnv,
    apiKey: string,
    subject: FeatureFlagSubject,
  ): Promise<FlagValues> {
    const id = cacheKey(subject);
    const hit = cache.get(id);

    if (hit && hit.expiresAt > now()) return hit.values;

    const pending = inFlight.get(id);

    if (pending) return pending;

    const run = async (): Promise<FlagValues> => {
      try {
        const { values, ttl } = await request(env, apiKey, subject);

        remember(id, values, ttl);

        return values;
      } finally {
        inFlight.delete(id);
      }
    };
    const promise = run();

    inFlight.set(id, promise);

    return promise;
  }

  /** Is `flag` on for this subject? Resolves `false` on any doubt; never rejects. */
  async function isFeatureEnabled(
    flag: FeatureFlag,
    subject: FeatureFlagSubject | null | undefined,
  ): Promise<boolean> {
    try {
      if (!isKnownFeatureFlag(flag)) {
        warn(
          `unknown:${String(flag)}`,
          `[feature-flags] "${String(flag)}" is not in the registry (src/lib/feature-flags/flags.ts); answering false.`,
        );

        return false;
      }

      const env = options.env();
      const override = resolveOverrides({
        raw: env.overrides,
        deployEnv: env.deployEnv,
        warn,
      })?.get(flag);

      if (override !== undefined) return override;

      const distinctId = subject?.distinctId;

      if (typeof distinctId !== "string" || !distinctId.trim()) return false;

      const apiKey = env.apiKey?.trim();

      if (!apiKey) return false;

      const values = await flagsFor(env, apiKey, {
        distinctId,
        personProperties: subject?.personProperties,
      });

      return values[flag] === true;
    } catch (err) {
      warn(
        "unexpected",
        `[feature-flags] "${String(flag)}" failed to evaluate; answering false: ${err instanceof Error ? err.message : String(err)}`,
      );

      return false;
    }
  }

  return {
    isFeatureEnabled,
    /** Tests only. */
    cacheSize: () => cache.size,
  };
}
