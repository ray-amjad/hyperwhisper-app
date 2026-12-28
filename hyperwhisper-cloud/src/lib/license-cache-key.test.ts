// No Redis key name may hold a raw account key (#2012). Runs on a real redis-server.

import { createHash } from 'node:crypto';
import { afterAll, beforeAll, beforeEach, describe, expect, test } from 'bun:test';
import { createUpstashRateLimitStore } from '../middleware/rate-limit';
import { redisServerPath, startTestRedis, type TestRedis } from '../test-support/redis-server';
import { createUpstashCreditHoldStore } from './credit-hold-store';
import { licenseCacheKey } from './license-cache-key';
import { cacheLicense, getCachedLicense, invalidateCachedLicense, type CachedLicense } from './redis-core';

const KEY = 'HW-CACHE-NAME-FIXTURE';
const POOL = 'pool-id-0123456789abcdef';

const valid = (issuedAtMs: number, creditPoolId?: string): CachedLicense => ({
  isValid: true, credits: 10, cachedAt: 'v', issuedAtMs, ...(creditPoolId ? { creditPoolId } : {}),
});

describe.skipIf(!redisServerPath)('account keys and Redis key names', () => {
  let redis: TestRedis;
  beforeAll(async () => { redis = await startTestRedis(); });
  afterAll(() => { redis?.stop(); });
  beforeEach(async () => { await redis.send('FLUSHALL'); });

  const read = (key = KEY) => getCachedLicense(() => redis.client, key);
  const write = (entry: CachedLicense) => cacheLicense(() => redis.client, KEY, entry);
  /** The key admission script, as `/transcribe` runs it: the entry it read, and its hold. */
  const admit = async (key = KEY, poolId?: string) => {
    const reply = await createUpstashRateLimitStore(() => redis.client).admitKey!({
      licenseKey: key,
      identifier: 'id',
      hold: { account: poolId ? `pool:${poolId}` : key, poolId, holdId: 'admitted', milli: 1_000, ttlMs: 60_000, provisional: false },
    });
    return { entry: reply!.licenseEntry as CachedLicense | null, hold: reply!.hold };
  };

  test.each([['with a credit pool', POOL], ['without one', undefined]])('no name holds the raw key, %s', async (_label, poolId) => {
    await write(valid(1, poolId));
    await read();
    expect((await admit(KEY, poolId)).hold).not.toBeNull();
    const store = createUpstashCreditHoldStore(() => redis.client);
    const reserved = await store.reserve({
      account: poolId ? `pool:${poolId}` : KEY, licenseKey: KEY, holdId: 'h', minMilli: 1_000, maxMilli: 1_000,
      balanceMilli: 10_000, nowMs: Date.now(), ttlMs: 60_000,
    });
    // It counts the hold the admission script took, so both use one name.
    expect(reserved).toEqual({ granted: true, holdMilli: 1_000, availableMilli: 9_000 });
    await invalidateCachedLicense(() => redis.client, KEY, 2);

    const names = await redis.send('KEYS', '*') as string[];
    expect(names).toContain(licenseCacheKey(KEY));
    expect(names.filter((name) => name.startsWith('credit_holds:'))).toHaveLength(1);
    expect(names.filter((name) => name.includes(KEY))).toEqual([]);
  });

  test('a rotated key stays refused when a "valid" asked before the rotation lands late', async () => {
    await write(valid(1_000));
    await invalidateCachedLicense(() => redis.client, KEY, 2_000);
    await write(valid(1_500));
    expect((await read())?.isValid).toBe(false);
    expect((await admit()).entry?.isValid).toBe(false);
  });

  test('sending the HASH of a key as an account key does not reach that key\'s entry', async () => {
    await write(valid(1_000));
    const hash = createHash('sha256').update(KEY).digest('hex');
    for (const guess of [hash, licenseCacheKey(KEY)]) {
      expect(await read(guess)).toBeNull();
      expect((await admit(guess)).entry).toBeNull();
    }
  });
});
