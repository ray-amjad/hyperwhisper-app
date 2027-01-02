// The combined admission scripts, run for real on a local redis-server, next to
// the separate calls they replace: @upstash/ratelimit's own sliding window and
// `RESERVE_HOLD_SCRIPT`. Same inputs, same clock, same answers.
//
// Skipped where no `redis-server` binary is on PATH.

import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, test } from 'bun:test';
import { Ratelimit } from '@upstash/ratelimit';
import { redisServerPath, startTestRedis, type TestRedis } from '../test-support/redis-server';
import {
  RATE_LIMITS,
  createUpstashRateLimitStore,
  type KeyAdmissionRequest,
  type RateLimitStore,
} from '../middleware/rate-limit';
import { createUpstashCreditHoldStore, holdKeys, toMilliCredits } from './credit-hold-store';
import { licenseCacheKey } from './license-cache-key';
import { roundToTenth } from './utils';

const MINUTE = 60_000;
// The start of a sliding window.
const WINDOW_START = Math.floor(1_800_000_000_000 / MINUTE) * MINUTE;
const KEY = 'HW-ADMISSION-FIXTURE';
const POOL = 'pool-id-0123456789abcdef';

const realDateNow = Date.now;
let redis: TestRedis;
let now = WINDOW_START;

/** Seeded, so a failure repeats. */
function random(seed: number): () => number {
  let state = seed;
  return () => {
    state = (state * 1_103_515_245 + 12_345) % 2_147_483_648;
    return state / 2_147_483_648;
  };
}

async function cacheEntry(entry: unknown, key: string = KEY): Promise<void> {
  await redis.send('SET', licenseCacheKey(key), typeof entry === 'string' ? entry : JSON.stringify(entry));
}

const valid = (extra: Record<string, unknown> = {}) => ({ isValid: true, credits: 100, cachedAt: 'x', ...extra });

const holdOf = (overrides: Partial<NonNullable<KeyAdmissionRequest['hold']>> = {}) => ({
  account: KEY, holdId: 'h1', milli: 1_000, ttlMs: 60_000, provisional: false, ...overrides,
});

describe.skipIf(!redisServerPath)('combined admission scripts', () => {
  beforeAll(async () => { redis = await startTestRedis(); });
  afterAll(() => { redis?.stop(); });

  let store: Required<RateLimitStore>;
  /** The library with nothing around it: what production ran before. */
  let library: (bucket: 'ip' | 'key') => Ratelimit;

  beforeEach(async () => {
    await redis.send('FLUSHALL');
    now = WINDOW_START;
    Date.now = () => now;
    store = createUpstashRateLimitStore(() => redis.client) as Required<RateLimitStore>;
    const limiters = {
      ip: new Ratelimit({ redis: redis.client, limiter: Ratelimit.slidingWindow(120, '60 s'), prefix: 'library:ip' }),
      key: new Ratelimit({ redis: redis.client, limiter: Ratelimit.slidingWindow(60, '60 s'), prefix: 'library:key' }),
    };
    library = (bucket) => limiters[bucket];
  });
  afterEach(() => { Date.now = realDateNow; });

  const combined = {
    ip: async () => (await store.admitIp('203.0.113.1')).verdict,
    key: async () => (await store.admitKey({ licenseKey: KEY, identifier: 'id' }))?.verdict
      // The bucket is known to be full: the gate then asks the plain check.
      ?? await store.limit('key', 'id'),
  };

  describe.each(['ip', 'key'] as const)('%s bucket against @upstash/ratelimit', (bucket) => {
    const limit = RATE_LIMITS[bucket];
    beforeEach(async () => { await cacheEntry(valid()); });

    async function both(): Promise<boolean> {
      const expected = await library(bucket).limit('id');
      const actual = await combined[bucket]();
      expect({ success: actual.success, reset: actual.reset }).toEqual({ success: expected.success, reset: expected.reset });
      return actual.success;
    }

    test(`allows exactly ${limit} in one window and refuses the next`, async () => {
      for (let i = 0; i < limit; i += 1) expect(await both()).toBe(true);
      expect(await both()).toBe(false);
      now += MINUTE - 1; // the last millisecond of the window
      expect(await both()).toBe(false);
    });

    test('weighs the previous window after a roll-over', async () => {
      now = WINDOW_START + MINUTE - 1;
      for (let i = 0; i < limit; i += 1) expect(await both()).toBe(true);
      now = WINDOW_START + MINUTE; // full weight: nothing is free yet
      expect(await both()).toBe(false);
      now = WINDOW_START + MINUTE + MINUTE / 2; // refused until this window ends
      expect(await both()).toBe(false);
      now = WINDOW_START + 2 * MINUTE; // the library still refuses on the reset instant itself
      expect(await both()).toBe(false);
      now += 1; // the previous window is now empty
      for (let i = 0; i < limit; i += 1) expect(await both()).toBe(true);
      expect(await both()).toBe(false);
    });

    test('half-way into the next window, half the previous one still counts', async () => {
      for (let i = 0; i < limit; i += 1) expect(await both()).toBe(true);
      now = WINDOW_START + MINUTE + MINUTE / 2;
      for (let i = 0; i < limit / 2; i += 1) expect(await both()).toBe(true);
      expect(await both()).toBe(false);
    });

    test('agrees on random traffic across many windows', async () => {
      const next = random(bucket === 'ip' ? 7 : 11);
      let refused = 0;
      for (let i = 0; i < 1_500; i += 1) {
        // Bursts, idle spells and jumps over whole windows.
        const roll = next();
        now += roll < 0.995 ? Math.floor(next() * (60_000 / limit)) : Math.floor(next() * 90_000);
        if (!await both()) refused += 1;
      }
      expect(refused).toBeGreaterThan(0);
      expect(refused).toBeLessThan(1_500);
    });
  });

  test('the combined and the separate checks share one bucket and one expiry', async () => {
    await cacheEntry(valid());
    for (let i = 0; i < 30; i += 1) {
      expect((await store.admitKey({ licenseKey: KEY, identifier: 'id' }))?.verdict?.success).toBe(true);
      expect((await store.limit('key', 'id')).success).toBe(true);
    }
    expect((await store.peek('key', 'id')).remaining).toBe(0);
    expect((await store.limit('key', 'id')).success).toBe(false);
    // Known full now, so nothing is sent.
    expect(await store.admitKey({ licenseKey: KEY, identifier: 'id' })).toBeNull();
    const ttl = Number(await redis.send('PTTL', `ratelimit:key:id:${WINDOW_START / MINUTE}`));
    expect(ttl).toBeGreaterThan(110_000);
    expect(ttl).toBeLessThanOrEqual(121_000);
  });

  test('the IP check returns the block entry, and nothing once the IP is refused', async () => {
    expect(await store.admitIp('203.0.113.1')).toMatchObject({ verdict: { success: true }, blockEntry: { value: null } });
    await redis.send('SET', 'ip_blocked:203.0.113.1', 'true');
    expect((await store.admitIp('203.0.113.1')).blockEntry).toEqual({ value: true });
    for (let i = 2; i < RATE_LIMITS.ip; i += 1) await store.admitIp('203.0.113.1');
    const refused = await store.admitIp('203.0.113.1');
    expect(refused.verdict.success).toBe(false);
    expect(refused.blockEntry).toBeUndefined();
  });

  test('ordered transcribe admission matches the old IP-then-key path', async () => {
    const ip = '203.0.113.44';
    const request = { licenseKey: KEY, identifier: 'parity-id', hold: holdOf() } satisfies KeyAdmissionRequest;
    const ipCurrent = `ratelimit:ip:${ip}:${WINDOW_START / MINUTE}`;
    const keyCurrent = `ratelimit:key:${request.identifier}:${WINDOW_START / MINUTE}`;
    const scenarios = [
      { name: 'admitted', status: 200 },
      { name: 'IP full', status: 429, seed: async () => { await redis.send('SET', ipCurrent, String(RATE_LIMITS.ip)); } },
      { name: 'blocked IP', status: 403, seed: async () => { await redis.send('SET', `ip_blocked:${ip}`, 'true'); } },
      { name: 'JSON-string blocked IP', status: 403, seed: async () => { await redis.send('SET', `ip_blocked:${ip}`, '"true"'); } },
      { name: 'IP full takes precedence over block', status: 429, seed: async () => {
        await redis.send('SET', ipCurrent, String(RATE_LIMITS.ip));
        await redis.send('SET', `ip_blocked:${ip}`, 'true');
      } },
      { name: 'key full', status: 429, seed: async () => { await redis.send('SET', keyCurrent, String(RATE_LIMITS.key)); } },
    ] as const;

    const snapshot = async (status: number, reply: unknown) => ({
      status,
      reply,
      ipCount: Number(await redis.send('GET', ipCurrent) ?? 0),
      keyCount: Number(await redis.send('GET', keyCurrent) ?? 0),
      holds: await redis.send('HGETALL', holdKeys(KEY).holds),
    });

    for (const scenario of scenarios) {
      await redis.send('FLUSHALL');
      now = WINDOW_START;
      await cacheEntry(valid());
      if ('seed' in scenario) await scenario.seed();
      const oldStore = createUpstashRateLimitStore(() => redis.client) as Required<RateLimitStore>;
      const oldIp = await oldStore.admitIp(ip);
      let oldStatus = 200;
      let oldKey: Awaited<ReturnType<typeof oldStore.admitKey>> = null;
      if (!oldIp.verdict.success) oldStatus = 429;
      else if (oldIp.blockEntry?.value === true || oldIp.blockEntry?.value === 'true') oldStatus = 403;
      else {
        oldKey = await oldStore.admitKey(request);
        if (oldKey?.verdict && !oldKey.verdict.success) oldStatus = 429;
      }
      const old = await snapshot(oldStatus, {
        ip: oldIp.verdict,
        block: oldIp.blockEntry?.value ?? null,
        key: oldKey?.verdict ?? null,
        licenseEntry: oldKey?.licenseEntry ?? null,
        hold: oldKey?.hold ?? null,
      });

      await redis.send('FLUSHALL');
      now = WINDOW_START;
      await cacheEntry(valid());
      if ('seed' in scenario) await scenario.seed();
      const newStore = createUpstashRateLimitStore(() => redis.client) as Required<RateLimitStore>;
      const combined = await newStore.admitTranscribe(ip, request);
      let newStatus = 200;
      if (!combined.ip.verdict.success) newStatus = 429;
      else if (combined.ip.blockEntry?.value === true || combined.ip.blockEntry?.value === 'true') newStatus = 403;
      else if (combined.key?.verdict && !combined.key.verdict.success) newStatus = 429;
      const actual = await snapshot(newStatus, {
        ip: combined.ip.verdict,
        block: combined.ip.blockEntry?.value ?? null,
        key: combined.key?.verdict ?? combined.keyVerdict ?? null,
        licenseEntry: combined.key?.licenseEntry ?? null,
        hold: combined.key?.hold ?? null,
      });

      expect(old.status).toBe(scenario.status);
      expect(actual).toEqual(old);
    }
  });

  test('a Redis error in the key step preserves the admitted IP result for key-only fallback', async () => {
    const ip = '203.0.113.45';
    const identifier = 'key-error-id';
    const keyCurrent = `ratelimit:key:${identifier}:${WINDOW_START / MINUTE}`;
    await cacheEntry(valid());
    await redis.send('SET', keyCurrent, 'not-a-number');

    const reply = await store.admitTranscribe(ip, { licenseKey: KEY, identifier, hold: holdOf() });
    expect(reply).toMatchObject({ ip: { verdict: { success: true } }, key: null, keyError: true });
    expect(Number(await redis.send('GET', `ratelimit:ip:${ip}:${WINDOW_START / MINUTE}`))).toBe(1);
    expect(await redis.send('GET', keyCurrent)).toBe('not-a-number');
    expect(await redis.send('KEYS', 'credit_holds:*')).toEqual([]);
  });

  test.each([
    ['no entry', null],
    ['a refused key', { isValid: false, credits: 0, cachedAt: 'x' }],
    ['text that is not JSON', '{"isValid":tr'],
    ['no validity', { credits: 5, cachedAt: 'x' }],
    ['credits that are not a number', { isValid: true, credits: '5', cachedAt: 'x' }],
    ['no timestamp', { isValid: true, credits: 5 }],
    ['a pool id of the wrong type', { isValid: true, credits: 5, cachedAt: 'x', creditPoolId: null }],
    ['an entry that is not an object', 'true'],
  ])('%s: the key gets no bucket and no hold', async (_name, entry) => {
    if (entry !== null) await cacheEntry(entry);
    const reply = await store.admitKey({ licenseKey: KEY, identifier: 'id', hold: holdOf() });
    expect(reply).toMatchObject({ verdict: null, hold: null });
    expect(await redis.send('KEYS', 'ratelimit:*')).toEqual([]);
    expect(await redis.send('KEYS', 'credit_holds*')).toEqual([]);
  });

  test('a rate-limited key holds nothing', async () => {
    await cacheEntry(valid());
    for (let i = 0; i < RATE_LIMITS.key; i += 1) await store.admitKey({ licenseKey: KEY, identifier: 'id' });
    const reply = await store.admitKey({ licenseKey: KEY, identifier: 'id', hold: holdOf() });
    expect(reply).toMatchObject({ verdict: { success: false }, hold: null });
    expect(await redis.send('KEYS', 'credit_holds*')).toEqual([]);
  });

  test('holds only under the pool the entry names', async () => {
    await cacheEntry(valid({ creditPoolId: POOL }));
    const guess = await store.admitKey({ licenseKey: KEY, identifier: 'id', hold: holdOf() });
    expect(guess).toMatchObject({ verdict: { success: true }, hold: null, licenseEntry: { creditPoolId: POOL } });
    expect(await redis.send('KEYS', 'credit_holds*')).toEqual([]);

    const pooled = { poolId: POOL, account: `pool:${POOL}` };
    const right = await store.admitKey({ licenseKey: KEY, identifier: 'id', hold: holdOf(pooled) });
    expect(right?.hold).toEqual({ granted: true, holdMilli: 1_000, availableMilli: 100_000 });
    expect(await redis.send('HGETALL', holdKeys(pooled.account).holds)).toEqual({ h1: '1000' } as never);

    // And the other way round: a pool that is gone from the entry.
    await cacheEntry(valid());
    expect((await store.admitKey({ licenseKey: KEY, identifier: 'id', hold: holdOf(pooled) }))?.hold).toBeNull();
  });

  test('after a licence API answer it counts and holds without reading the entry', async () => {
    const reply = await store.admitKey({ licenseKey: KEY, identifier: 'id', authedBalanceMilli: 5_000, hold: holdOf() });
    expect(reply).toEqual({
      licenseEntry: null,
      verdict: { success: true, reset: WINDOW_START + MINUTE },
      hold: { granted: true, holdMilli: 1_000, availableMilli: 5_000 },
    });
  });

  test('the hold is the one RESERVE_HOLD_SCRIPT takes, over random balances and holds', async () => {
    const next = random(23);
    const separate = createUpstashCreditHoldStore(() => redis.client);
    let granted = 0;
    let refused = 0;
    for (let round = 0; round < 150; round += 1) {
      await redis.send('FLUSHALL');
      const credits = Math.round(next() * 3_000) / 100 + (next() < 0.2 ? 0.049_999 : 0);
      const pooled = next() < 0.6;
      const poolCredits = Math.round(next() * 3_000) / 100;
      const milli = Math.ceil(next() * 80) * 100;
      const provisional = next() < 0.5;
      const others = Array.from({ length: Math.floor(next() * 4) }, (_, i) => ({
        holdId: `other${i}`, milli: Math.ceil(next() * 40) * 100, provisional: next() < 0.5, expired: next() < 0.2,
      }));
      const results = [];
      // Two keys with the same state, one per path.
      for (const path of ['separate', 'combined'] as const) {
        const licenseKey = `${KEY}-${path}`;
        const poolId = pooled ? `${POOL}-${path}` : undefined;
        const account = poolId ? `pool:${poolId}` : licenseKey;
        await cacheEntry(valid({ credits, ...(poolId ? { creditPoolId: poolId } : {}) }), licenseKey);
        if (poolId) await redis.send('SET', holdKeys(account).poolBalance, JSON.stringify({ credits: poolCredits, cachedAt: 'x' }));
        for (const other of others) {
          await separate.reserve({
            account, licenseKey, holdId: other.holdId, minMilli: other.milli, maxMilli: other.milli, balanceMilli: 10_000_000,
            nowMs: now - (other.expired ? 120_000 : 0), ttlMs: 60_000, provisional: other.provisional,
          });
        }
        const balanceMilli = toMilliCredits(roundToTenth(credits));
        const request = { account, licenseKey, holdId: 'mine', minMilli: milli, maxMilli: milli, balanceMilli, nowMs: now, ttlMs: 60_000, provisional };
        const result = path === 'separate'
          // `validateCredits` refuses a balance below the estimate before it holds.
          ? (balanceMilli < milli ? null : await separate.reserve(request))
          : (await store.admitKey({ licenseKey, identifier: licenseKey, hold: { poolId, account, holdId: 'mine', milli, ttlMs: 60_000, provisional } }))!.hold;
        results.push({
          result,
          holds: await redis.send('HGETALL', holdKeys(account).holds),
          expiry: await redis.send('ZRANGE', holdKeys(account).expiry, '0', '-1'),
        });
        if (path === 'combined') { if (result?.granted) granted += 1; else refused += 1; }
      }
      expect(results[1]).toEqual(results[0]!);
    }
    expect(granted).toBeGreaterThan(20);
    expect(refused).toBeGreaterThan(20);
  });
});
