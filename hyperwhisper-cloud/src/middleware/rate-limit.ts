// REQUEST RATE LIMITS (issue #2010)
//
// Upstash sliding windows on the cloud's own Upstash database, in four buckets
// (Ray, 2026-10-19):
//
//   - `ip`         120 requests / 60 s per client IP, BEFORE auth. A Hono
//                  middleware (`ipRateLimit`) that `index.ts` puts in front of
//                  `/transcribe`, `/post-process`, `/usage` and every
//                  `/ws/streaming-*` upgrade, so a flood costs no body parse
//                  and no licence lookup.
//   - `key`        60 requests / 60 s per account key, AFTER auth. Each of the
//                  four route families calls `keyRateLimitResponse` right after
//                  `validateAuth` accepts the key and before any credit hold, so
//                  a junk key never gets a bucket and a 429 holds no credits.
//   - `ws_upgrade` 10 `/ws/streaming-*` upgrades / 60 s per account key, on top
//                  of the `key` bucket (an upgrade counts against both).
//   - `license_lookup` 20 licence lookups / 60 s per client network, counted
//                  only when `validateAuth` is about to ask the site (a cache
//                  miss or a forced refresh). Every machine in a Fly region
//                  shares the site's allowance, so no one caller may use it up.
//
// The IP comes from `getClientIP` — the same helper `isIPBlocked` uses — so an
// off-edge caller lands in the shared `unknown` bucket rather than choosing its
// own IP. The account key is never a Redis key: it is the bearer credential, so
// the identifier is its SHA-256 (see `keyIdentifier`).
//
// Over the limit: HTTP 429, a `Retry-After` header in whole seconds, and the
// service's usual `{ error, message, ... }` JSON body (`lib/responses.ts`).
//
// UPSTASH UNAVAILABLE FAILS OPEN, like `isIPBlocked`: an unconfigured store, a
// thrown Upstash error, or a call slower than `RATE_LIMIT_TIMEOUT_MS` serves the
// request and logs `rate_limit.unavailable`. @upstash/ratelimit itself resolves
// `{ success: true, reason: 'timeout' }` when its timeout fires; that is the
// fail-open we want, and it is logged too so a disabled limiter is visible.

import { createHash } from 'node:crypto';
import type { Context, Next } from 'hono';
import { Ratelimit } from '@upstash/ratelimit';
import { errors, type Redis } from '@upstash/redis';
import {
  IP_ADMISSION_SCRIPT,
  KEY_ADMISSION_SCRIPT,
  TRANSCRIBE_ADMISSION_SCRIPT,
  runScript,
  slidingWindowKeys,
} from '../lib/admission-scripts';
import { holdKeys, parseReserveReply, type ReserveHoldResult } from '../lib/credit-hold-store';
import { createRedisGetter, RedisNotConfiguredError } from '../lib/redis-client';
import { ipBlockKey } from '../lib/redis-core';
import { getClientIP } from '../lib/request-id';
import { errorResponse } from '../lib/responses';
import { toRedactedLogLine } from '../lib/log-redaction';

export const RATE_LIMIT_WINDOW_SECONDS = 60;

/** Requests allowed per `RATE_LIMIT_WINDOW_SECONDS`, per bucket. */
export const RATE_LIMITS = {
  ip: 120,
  key: 60,
  ws_upgrade: 10,
  license_lookup: 20,
} as const;

export type RateLimitBucket = keyof typeof RATE_LIMITS;

/**
 * How long one Upstash check may take before the request is served anyway.
 * Upstash's own default is 5 s; a brownout should cost a dictation well under
 * that, and a request runs at most four checks (ip, license_lookup, ws_upgrade, key).
 */
export const RATE_LIMIT_TIMEOUT_MS = 1_000;

/** What a store answers for one check. `reset` is the window end, unix ms. */
export interface RateLimitVerdict {
  success: boolean;
  reset: number;
  /** Set by @upstash/ratelimit; `'timeout'` means it gave up and let the request through. */
  reason?: string;
}

/** What a bucket has left, read without counting a request. */
export interface RateLimitPeek {
  remaining: number;
  reset: number;
}

/** The `ip` bucket's verdict, with the IP block entry read in the same round trip. */
export interface IpAdmission {
  verdict: RateLimitVerdict;
  /** Absent when it was not read (over the limit, or the check timed out). */
  blockEntry?: { value: unknown };
}

export interface KeyAdmissionRequest {
  licenseKey: string;
  /** The `key` bucket's identifier (`keyIdentifier`). */
  identifier: string;
  /**
   * The balance the licence API just reported, once it has accepted the key.
   * Absent: the cached licence entry decides, and is returned.
   */
  authedBalanceMilli?: number;
  /** The request's first credit hold, if it takes one. */
  hold?: {
    /** The credit pool the caller expects; another one in the entry holds nothing. */
    poolId?: string;
    account: string;
    holdId: string;
    milli: number;
    ttlMs: number;
    provisional: boolean;
  };
}

export interface KeyAdmissionReply {
  /** The licence entry as the client parsed it; `null` if absent or not read. */
  licenseEntry: unknown;
  /** `null`: the key was not counted. */
  verdict: RateLimitVerdict | null;
  /** `null`: no hold was tried. */
  hold: ReserveHoldResult | null;
}

export interface TranscribeAdmissionReply {
  ip: IpAdmission;
  key: KeyAdmissionReply | null;
  /** The key was already full in this process, so auth must read the cache separately. */
  keyVerdict?: RateLimitVerdict;
  /** The IP step succeeded, but Redis refused the key step. */
  keyError?: true;
}

/** The operations the limiter needs. Throwing means "unavailable": fail open. */
export interface RateLimitStore {
  limit(bucket: RateLimitBucket, identifier: string): Promise<RateLimitVerdict>;
  /** `limit('ip', ip)` and the IP block read, in one round trip. Optional. */
  admitIp?(ip: string): Promise<IpAdmission>;
  /**
   * Licence cache read, `key` bucket and first credit hold, in one round trip.
   * Optional. `null` means nothing was sent (the bucket is known to be full):
   * make the separate calls. `middleware/key-admission.ts` is its one caller.
   */
  admitKey?(request: KeyAdmissionRequest): Promise<KeyAdmissionReply | null>;
  /** Ordered IP, block, cached licence, key bucket and first hold for /transcribe. */
  admitTranscribe?(ip: string, request: KeyAdmissionRequest): Promise<TranscribeAdmissionReply>;
  /**
   * Read a bucket without spending a slot, so a request checked against two
   * buckets is refused before either is counted. Optional: without it, the
   * buckets are only counted in order.
   */
  peek?(bucket: RateLimitBucket, identifier: string): Promise<RateLimitPeek>;
}

/** A reply of the wrong shape is still an answer, not a lost connection. */
function admittedHold(reply: unknown[]): ReserveHoldResult {
  try {
    return parseReserveReply(reply);
  } catch (error) {
    throw new errors.UpstashError(error instanceof Error ? error.message : 'unexpected credit hold reply');
  }
}

/** What @upstash/ratelimit answers when its timeout fires: served, and logged. */
const TIMEOUT_VERDICT: RateLimitVerdict = { success: true, reset: 0, reason: 'timeout' };

/**
 * The production store: one `Ratelimit` per bucket, built on first use so a
 * process (or a test) that never reaches a limited route needs no Upstash env.
 * The getter THROWS when the env is missing; `checkRateLimit` turns that into a
 * fail-open like any other store error.
 */
export function createUpstashRateLimitStore(
  getRedis: () => Redis,
  timeoutMs: number = RATE_LIMIT_TIMEOUT_MS,
): RateLimitStore {
  const limiters = new Map<RateLimitBucket, Ratelimit>();
  // The library's own memory of full buckets: until the window it was refused in
  // ends, an identifier is refused again without a Redis call. Shared, so the
  // combined checks below keep that rule and see the library's refusals.
  const fullUntil: Record<RateLimitBucket, Map<string, number>> = {
    ip: new Map(), key: new Map(), ws_upgrade: new Map(), license_lookup: new Map(),
  };
  const windowMs = RATE_LIMIT_WINDOW_SECONDS * 1000;
  const prefixOf = (bucket: RateLimitBucket): string => `ratelimit:${bucket}`;
  const knownFull = (bucket: RateLimitBucket, identifier: string): boolean => {
    const entry = `${prefixOf(bucket)}:${identifier}`;
    const reset = fullUntil[bucket].get(entry);
    if (reset === undefined) return false;
    if (reset >= Date.now()) return true;
    // The library drops an expired entry when it next sees it; so does this.
    fullUntil[bucket].delete(entry);
    return false;
  };
  const knownFullReset = (bucket: RateLimitBucket, identifier: string): number | undefined => {
    const entry = `${prefixOf(bucket)}:${identifier}`;
    const reset = fullUntil[bucket].get(entry);
    if (reset === undefined || reset < Date.now()) {
      fullUntil[bucket].delete(entry);
      return undefined;
    }
    return reset;
  };
  /** The library's verdict for what one of the combined scripts answered. */
  const verdictOf = (bucket: RateLimitBucket, identifier: string, remaining: unknown, now: number): RateLimitVerdict => {
    const left = Number(remaining);
    if (!Number.isFinite(left)) throw new errors.UpstashError('unexpected rate limit reply');
    const reset = (Math.floor(now / windowMs) + 1) * windowMs;
    if (left < 0) fullUntil[bucket].set(`${prefixOf(bucket)}:${identifier}`, reset);
    return { success: left >= 0, reset };
  };
  const limiterFor = (bucket: RateLimitBucket): Ratelimit => {
    let limiter = limiters.get(bucket);
    if (!limiter) {
      limiter = new Ratelimit({
        redis: getRedis(),
        limiter: Ratelimit.slidingWindow(RATE_LIMITS[bucket], `${RATE_LIMIT_WINDOW_SECONDS} s`),
        prefix: prefixOf(bucket),
        timeout: timeoutMs,
        ephemeralCache: fullUntil[bucket],
        analytics: false,
      });
      limiters.set(bucket, limiter);
    }
    return limiter;
  };
  return {
    async limit(bucket, identifier) {
      const { success, reset, reason } = await limiterFor(bucket).limit(identifier);
      return { success, reset, reason };
    },
    async admitIp(ip) {
      if (knownFull('ip', ip)) return { verdict: await this.limit('ip', ip) };
      const now = Date.now();
      const [current, previous] = slidingWindowKeys(prefixOf('ip'), ip, now, windowMs);
      const check = (async (): Promise<IpAdmission> => {
        try {
          const reply = await runScript(getRedis(), IP_ADMISSION_SCRIPT, [current, previous, ipBlockKey(ip)], [
            String(RATE_LIMITS.ip), String(now), String(windowMs),
          ]);
          if (!Array.isArray(reply)) throw new errors.UpstashError('unexpected ip admission reply');
          const verdict = verdictOf('ip', ip, reply[0], now);
          return verdict.success ? { verdict, blockEntry: { value: reply[1] ?? null } } : { verdict };
        } catch (error) {
          // The database answered, but not to this script: the library's own
          // check may still work, and a broken script must not turn the limit off.
          if (!(error instanceof errors.UpstashError)) throw error;
          console.error(JSON.stringify({ event: 'ip_admission.unavailable', error: toRedactedLogLine(error) }));
          return { verdict: await this.limit('ip', ip) };
        }
      })();
      // Same deadline and same answer as the library's own `timeout`.
      let timer: ReturnType<typeof setTimeout> | undefined;
      const timedOut = new Promise<IpAdmission>((resolve) => {
        timer = setTimeout(() => resolve({ verdict: TIMEOUT_VERDICT }), timeoutMs);
      });
      try {
        return await Promise.race([check, timedOut]);
      } finally {
        clearTimeout(timer);
      }
    },
    async admitKey({ licenseKey, identifier, authedBalanceMilli, hold }) {
      if (knownFull('key', identifier)) return null;
      const now = Date.now();
      const startedAt = performance.now();
      const [current, previous] = slidingWindowKeys(prefixOf('key'), identifier, now, windowMs);
      const keys = holdKeys(hold?.account ?? licenseKey, licenseKey);
      const reply = await runScript(
        getRedis(),
        KEY_ADMISSION_SCRIPT,
        [keys.license, current, previous, keys.holds, keys.expiry, keys.poolBalance],
        [
          String(RATE_LIMITS.key),
          String(now),
          String(windowMs),
          authedBalanceMilli === undefined ? '' : String(authedBalanceMilli),
          hold?.poolId ?? '',
          hold?.holdId ?? '',
          String(hold?.milli ?? 0),
          String(hold?.ttlMs ?? 0),
          hold?.provisional ? '1' : '0',
        ],
      );
      if (!Array.isArray(reply) || reply.length < 1) throw new errors.UpstashError('unexpected key admission reply');
      const [licenseEntry = null, remaining = null, granted = null, holdMilli, availableMilli] = reply as unknown[];
      const verdict = remaining === null ? null : verdictOf('key', identifier, remaining, now);
      return {
        licenseEntry,
        // A limiter answer slower than the limiter's deadline never refuses. The
        // call itself is not cut off there: auth needs the entry it carries.
        verdict: verdict && performance.now() - startedAt >= timeoutMs ? TIMEOUT_VERDICT : verdict,
        hold: granted === null ? null : admittedHold([granted, holdMilli, availableMilli]),
      };
    },
    async admitTranscribe(ip, { licenseKey, identifier, authedBalanceMilli, hold }) {
      if (knownFull('ip', ip)) return { ip: { verdict: await this.limit('ip', ip) }, key: null };

      const now = Date.now();
      const startedAt = performance.now();
      const windowMs = RATE_LIMIT_WINDOW_SECONDS * 1000;
      const [ipCurrent, ipPrevious] = slidingWindowKeys(prefixOf('ip'), ip, now, windowMs);
      const [keyCurrent, keyPrevious] = slidingWindowKeys(prefixOf('key'), identifier, now, windowMs);
      const keys = holdKeys(hold?.account ?? licenseKey, licenseKey);
      const keyWasKnownFull = knownFull('key', identifier);
      const reply = await runScript(getRedis(), TRANSCRIBE_ADMISSION_SCRIPT,
        [ipCurrent, ipPrevious, ipBlockKey(ip), keys.license, keyCurrent, keyPrevious,
          keys.holds, keys.expiry, keys.poolBalance],
        [
          String(RATE_LIMITS.ip), String(now), String(windowMs),
          String(RATE_LIMITS.key),
          authedBalanceMilli === undefined ? '' : String(authedBalanceMilli),
          hold?.poolId ?? '', hold?.holdId ?? '', String(hold?.milli ?? 0),
          String(hold?.ttlMs ?? 0), hold?.provisional ? '1' : '0', keyWasKnownFull ? '1' : '0',
        ]);
      if (!Array.isArray(reply) || typeof reply[0] !== 'string') {
        throw new errors.UpstashError('unexpected transcribe admission reply');
      }
      const [status, ipRemaining, rawBlock, rawKeyReply] = reply as unknown[];
      const ipVerdict = verdictOf('ip', ip, ipRemaining, now);
      const slowIpRefusal = !ipVerdict.success && performance.now() - startedAt >= timeoutMs;
      const ipResult: IpAdmission = slowIpRefusal
        ? { verdict: TIMEOUT_VERDICT }
        : status === 'ip_full'
          ? { verdict: ipVerdict }
          : { verdict: ipVerdict, blockEntry: { value: rawBlock ?? null } };

      if (!ipVerdict.success && !slowIpRefusal) return { ip: ipResult, key: null };
      if (status === 'ip_blocked') return { ip: ipResult, key: null };
      if (slowIpRefusal) return { ip: ipResult, key: null };

      if (status === 'key_known_full') {
        const reset = knownFullReset('key', identifier);
        if (reset === undefined) return { ip: ipResult, key: null, keyError: true };
        return { ip: ipResult, key: null, keyVerdict: { success: false, reset } };
      }
      if (status === 'key_error') return { ip: ipResult, key: null, keyError: true };
      if (status !== 'admitted' || !Array.isArray(rawKeyReply) || rawKeyReply.length < 1) {
        throw new errors.UpstashError('unexpected transcribe admission key reply');
      }
      const [licenseEntry = null, remaining = null, granted = null, holdMilli, availableMilli] = rawKeyReply as unknown[];
      const keyVerdict = remaining === null || remaining === false ? null : verdictOf('key', identifier, remaining, now);
      const keyReply: KeyAdmissionReply = {
        licenseEntry,
        verdict: keyVerdict && performance.now() - startedAt >= timeoutMs ? TIMEOUT_VERDICT : keyVerdict,
        hold: granted === null || granted === false ? null : admittedHold([granted, holdMilli, availableMilli]),
      };
      return { ip: ipResult, key: keyReply };
    },
    async peek(bucket, identifier) {
      // getRemaining has no `timeout` of its own (only limit() does), so bound
      // it here: a hung Upstash must not hold the upgrade. A timeout throws,
      // and the caller treats that as "not full".
      let timer: ReturnType<typeof setTimeout> | undefined;
      const timedOut = new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error('rate limit peek timed out')), timeoutMs);
      });
      try {
        const { remaining, reset } = await Promise.race([limiterFor(bucket).getRemaining(identifier), timedOut]);
        return { remaining, reset };
      } finally {
        clearTimeout(timer);
      }
    },
  };
}

// Its own lazily built client, like `middleware/credit-holds.ts`: `lib/redis.ts`
// is replaced process-wide by a dozen suites' `mock.module`. Same database,
// same env vars.
const productionStore = createUpstashRateLimitStore(createRedisGetter());
let storeOverride: RateLimitStore | null = null;

/** Test-only: install a store, or `null` for the real Upstash one. */
export function setRateLimitStoreForTests(store: RateLimitStore | null): void {
  storeOverride = store;
}

function currentStore(): RateLimitStore {
  return storeOverride ?? productionStore;
}

// "Not configured" is a process-wide fact, so it is said once, not per request.
let notConfiguredLogged = false;

function logUnavailable(bucket: RateLimitBucket, reason: 'timeout' | 'store_error', error?: unknown): void {
  const notConfigured = error instanceof RedisNotConfiguredError;
  if (notConfigured) {
    if (notConfiguredLogged) return;
    notConfiguredLogged = true;
  }
  // The identifier (an IP or a key hash) is deliberately not logged; the error
  // goes through the shared redaction, which bounds any echoed command payload.
  console.warn(JSON.stringify({
    event: 'rate_limit.unavailable',
    bucket,
    reason: notConfigured ? 'not_configured' : reason,
    failOpen: true,
    ...(error === undefined ? {} : { error: toRedactedLogLine(error) }),
  }));
}

/** Record a combined admission transport failure on the IP limiter's fail-open path. */
export function logRateLimitUnavailable(bucket: RateLimitBucket, error: unknown): void {
  logUnavailable(bucket, 'store_error', error);
}

export type RateLimitDecision =
  | { limited: false }
  | { limited: true; retryAfterSeconds: number };

/** Seconds until the window frees a slot: at least 1, at most one window. */
function retryAfterSeconds(reset: number, now: number): number {
  if (!Number.isFinite(reset) || reset <= now) return 1;
  return Math.min(RATE_LIMIT_WINDOW_SECONDS, Math.max(1, Math.ceil((reset - now) / 1000)));
}

/** Count one request against `bucket`. Never throws: any store failure is "not limited". */
export async function checkRateLimit(bucket: RateLimitBucket, identifier: string): Promise<RateLimitDecision> {
  return decide(bucket, () => currentStore().limit(bucket, identifier));
}

async function decide(bucket: RateLimitBucket, check: () => Promise<RateLimitVerdict>): Promise<RateLimitDecision> {
  try {
    return decisionFor(bucket, await check());
  } catch (error) {
    logUnavailable(bucket, 'store_error', error);
    return { limited: false };
  }
}

function decisionFor(bucket: RateLimitBucket, verdict: RateLimitVerdict): RateLimitDecision {
  if (verdict.reason === 'timeout') {
    logUnavailable(bucket, 'timeout');
  }
  if (verdict.success) return { limited: false };
  return { limited: true, retryAfterSeconds: retryAfterSeconds(verdict.reset, Date.now()) };
}

/** The 429 every limited route returns. */
export function rateLimitedResponse(retryAfter: number): Response {
  const response = errorResponse(
    429,
    'Too many requests',
    `Rate limit exceeded. Try again in ${retryAfter} second${retryAfter === 1 ? '' : 's'}.`,
    { retry_after_seconds: retryAfter },
  );
  response.headers.set('Retry-After', String(retryAfter));
  return response;
}

function logRejected(endpoint: string, bucket: RateLimitBucket, retryAfter: number): void {
  // Never the IP or the key: the bucket and the path say enough.
  console.log(JSON.stringify({
    event: 'rate_limit.rejected',
    endpoint,
    bucket,
    retryAfterSeconds: retryAfter,
  }));
}

/**
 * The per-key identifier. The account key is the bearer credential for every
 * request, so it must not sit in Redis as a key name, where the Upstash console
 * and any echoed command would show it.
 */
export function keyIdentifier(licenseKey: string): string {
  // The site trims the key before its lookup, and its key column may compare
  // case-insensitively, so ` KEY`, `KEY` and `key` are one account and must be
  // one bucket; otherwise rotating whitespace or case dodges the limit.
  return createHash('sha256').update(licenseKey.trim().toUpperCase()).digest('hex');
}

/**
 * The caller's network: an IPv4 address as is, an IPv6 address as its /64, the
 * block one subscriber is given. Anything else (`unknown`) stays as it is.
 */
export function clientNetwork(ip: string): string {
  if (!ip.includes(':') || ip.includes('.')) return ip;
  const [head = '', tail] = ip.toLowerCase().split('::');
  const left = head ? head.split(':') : [];
  const right = tail ? tail.split(':') : [];
  const groups = tail === undefined
    ? left
    : [...left, ...Array<string>(Math.max(0, 8 - left.length - right.length)).fill('0'), ...right];
  return `${groups.slice(0, 4).map((group) => group.replace(/^0+(?=.)/, '')).join(':')}::/64`;
}

/**
 * Count one licence lookup the site is about to be asked for. Returns the 429
 * to send instead, or `null` to carry on. `validateAuth` is its one caller.
 */
export async function licenseLookupLimitResponse(clientIP: string): Promise<Response | null> {
  const decision = await checkRateLimit('license_lookup', clientNetwork(clientIP));
  if (!decision.limited) return null;
  logRejected('/api/license/validate', 'license_lookup', decision.retryAfterSeconds);
  return rateLimitedResponse(decision.retryAfterSeconds);
}

// The block entry `ipRateLimit` read along with the bucket, for the request gate.
const ipBlockReads = new WeakMap<Context, { ip: string; value: unknown }>();

/**
 * The IP block entry already read for this request, or `undefined` when the
 * caller has to read it: no `ipRateLimit` ran, or its check failed or timed out.
 */
export function ipBlockReadFor(c: Context, ip: string): { value: unknown } | undefined {
  const read = ipBlockReads.get(c);
  return read?.ip === ip ? read : undefined;
}

/** Hono middleware: the per-IP bucket, before the route parses a body or looks up a key. */
export async function ipRateLimit(c: Context, next: Next): Promise<Response | void> {
  const ip = getClientIP(c);
  const response = await ipRateLimitResponse(c.req.path, ip, c);
  if (response) return response;
  await next();
}

/** Count one IP request and remember the block entry when its script returned it. */
export async function ipRateLimitResponse(endpoint: string, ip: string, c?: Context): Promise<Response | null> {
  const store = currentStore();
  const decision = await decide('ip', async () => {
    if (!store.admitIp) return store.limit('ip', ip);
    const { verdict, blockEntry } = await store.admitIp(ip);
    if (blockEntry && c) ipBlockReads.set(c, { ip, value: blockEntry.value });
    return verdict;
  });
  if (decision.limited) {
    logRejected(endpoint, 'ip', decision.retryAfterSeconds);
    return rateLimitedResponse(decision.retryAfterSeconds);
  }
  return null;
}

/**
 * A bucket that is already full, read without counting, or `null`. Any store
 * failure is "not full": the counted check that follows decides, and fails open.
 */
async function firstFullBucket(
  buckets: readonly RateLimitBucket[],
  identifier: string,
): Promise<{ bucket: RateLimitBucket; retryAfterSeconds: number } | null> {
  const store = currentStore();
  if (!store.peek) return null;
  for (const bucket of buckets) {
    try {
      const { remaining, reset } = await store.peek(bucket, identifier);
      if (remaining <= 0) return { bucket, retryAfterSeconds: retryAfterSeconds(reset, Date.now()) };
    } catch {
      return null;
    }
  }
  return null;
}

/** The current store's combined key check, if it has one. */
export function keyAdmissionStore(): Pick<Required<RateLimitStore>, 'admitKey'> | null {
  const store = currentStore();
  return store.admitKey ? { admitKey: (request) => store.admitKey!(request) } : null;
}

/** The ordered transcribe admission script, when the current store supports it. */
export function transcribeAdmissionStore(): Pick<Required<RateLimitStore>, 'admitTranscribe'> | null {
  const store = currentStore();
  return store.admitTranscribe ? { admitTranscribe: (ip, request) => store.admitTranscribe!(ip, request) } : null;
}

/** The 429 for a `key` verdict the combined check returned, or `null` to carry on. */
export function keyVerdictResponse(endpoint: string, verdict: RateLimitVerdict): Response | null {
  return verdictResponse(endpoint, 'key', verdict);
}

/** The 429 for an `ip` verdict the combined transcribe check returned. */
export function ipVerdictResponse(endpoint: string, verdict: RateLimitVerdict): Response | null {
  return verdictResponse(endpoint, 'ip', verdict);
}

function verdictResponse(endpoint: string, bucket: RateLimitBucket, verdict: RateLimitVerdict): Response | null {
  const decision = decisionFor(bucket, verdict);
  if (!decision.limited) return null;
  logRejected(endpoint, bucket, decision.retryAfterSeconds);
  return rateLimitedResponse(decision.retryAfterSeconds);
}

/**
 * The per-key buckets, for a route to call once `validateAuth` has accepted the
 * key. Returns the 429 to send, or `null` to carry on. With more than one
 * bucket, every bucket is read first and a full one refuses the request before
 * any slot is counted, so a refusal from one bucket never spends the other's.
 */
export async function keyRateLimitResponse(
  endpoint: string,
  licenseKey: string,
  buckets: readonly RateLimitBucket[] = ['key'],
): Promise<Response | null> {
  const identifier = keyIdentifier(licenseKey);
  if (buckets.length > 1) {
    const full = await firstFullBucket(buckets, identifier);
    if (full) {
      logRejected(endpoint, full.bucket, full.retryAfterSeconds);
      return rateLimitedResponse(full.retryAfterSeconds);
    }
  }
  for (const bucket of buckets) {
    const decision = await checkRateLimit(bucket, identifier);
    if (decision.limited) {
      logRejected(endpoint, bucket, decision.retryAfterSeconds);
      return rateLimitedResponse(decision.retryAfterSeconds);
    }
  }
  return null;
}
