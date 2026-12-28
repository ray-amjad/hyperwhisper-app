// The licence entry under its hashed name, next to machines on the build that
// still uses `license:<raw key>` (#2012), on a real redis-server. The old build
// is played by raw commands on the old name.

import { createHash } from 'node:crypto';
import { afterAll, beforeAll, beforeEach, describe, expect, test } from 'bun:test';
import { createUpstashRateLimitStore } from '../middleware/rate-limit';
import { redisServerPath, startTestRedis, type TestRedis } from '../test-support/redis-server';
import { createUpstashCreditHoldStore } from './credit-hold-store';
import { legacyLicenseCacheKey, licenseCacheKey, newerLicense } from './license-cache-key';
import { cacheLicense, getCachedLicense, invalidateCachedLicense, WRITE_LICENSE_SCRIPT, type CachedLicense } from './redis-core';

const KEY = 'HW-ROLL-OVER-FIXTURE';
const POOL = 'pool-id-0123456789abcdef';
const OLD = legacyLicenseCacheKey(KEY);
const NEW = licenseCacheKey(KEY);

const valid = (issuedAtMs: number, credits = 10): CachedLicense => ({ isValid: true, credits, cachedAt: 'v', issuedAtMs });
const refused = (issuedAtMs: number): CachedLicense => ({ isValid: false, credits: 0, cachedAt: 'r', issuedAtMs });

describe('newerLicense', () => {
  test('the later call wins, a tie goes to the refusal, an unstamped old entry never wins', () => {
    expect(newerLicense(valid(1), refused(2))).toEqual(refused(2));
    expect(newerLicense(refused(2), valid(1))).toEqual(refused(2));
    expect(newerLicense(valid(1), refused(1))).toEqual(refused(1));
    expect(newerLicense(refused(1), valid(1))).toEqual(refused(1));
    expect(newerLicense(valid(1), { ...refused(0), issuedAtMs: undefined })).toEqual(valid(1));
    expect(newerLicense(null, valid(1))).toEqual(valid(1));
    expect(newerLicense(valid(1), null)).toEqual(valid(1));
  });
});

describe.skipIf(!redisServerPath)('two builds on one Redis', () => {
  let redis: TestRedis;
  beforeAll(async () => { redis = await startTestRedis(); });
  afterAll(() => { redis?.stop(); });
  beforeEach(async () => { await redis.send('FLUSHALL'); });

  const oldBuildWrites = (entry: CachedLicense, ttl = 3600) => redis.send('SET', OLD, JSON.stringify(entry), 'EX', String(ttl));
  const oldBuildReads = async () => JSON.parse(await redis.send('GET', OLD) as string ?? 'null') as CachedLicense | null;
  const read = () => getCachedLicense(() => redis.client, KEY);
  const write = (entry: CachedLicense, key = KEY) => cacheLicense(() => redis.client, key, entry);
  /** The key admission script, as `/transcribe` runs it: the entry it read, and its hold. */
  const admit = async (milli = 1_000, key = KEY) => {
    const account = `pool:${POOL}`;
    const reply = await createUpstashRateLimitStore(() => redis.client).admitKey!({
      licenseKey: key,
      identifier: 'id',
      hold: { account, poolId: POOL, holdId: crypto.randomUUID(), milli, ttlMs: 60_000, provisional: false },
    });
    return { entry: reply!.licenseEntry as CachedLicense | null, verdict: reply!.verdict, hold: reply!.hold };
  };
  const reserve = (milli: number, balanceMilli: number) => createUpstashCreditHoldStore(() => redis.client).reserve({
    account: `pool:${POOL}`, licenseKey: KEY, holdId: 'h', minMilli: milli, maxMilli: milli, balanceMilli, nowMs: Date.now(), ttlMs: 60_000,
  });

  test('only the old entry\'s name holds the raw key', async () => {
    await write({ ...valid(1), creditPoolId: POOL });
    await read();
    await admit();
    await reserve(1_000, 10_000);
    await invalidateCachedLicense(() => redis.client, KEY, 2);
    const names = await redis.send('KEYS', '*') as string[];
    expect(names).toContain(NEW);
    expect(names.filter((name) => name.includes(KEY))).toEqual([OLD]);
  });

  test('a refusal an OLD machine wrote beats the valid entry a new one cached before it', async () => {
    await write(valid(1_000));
    await oldBuildWrites(refused(2_000));
    expect(await read()).toEqual(refused(2_000));
    const { entry, verdict, hold } = await admit();
    expect(entry).toEqual(refused(2_000));
    expect(verdict).toBeNull();
    expect(hold).toBeNull();
    // A slow "valid" asked before the refusal does not undo it either.
    await write(valid(1_500));
    expect((await read())?.isValid).toBe(false);
  });

  test('a rotation handled by a NEW machine is seen by the old ones', async () => {
    await oldBuildWrites(valid(1_000));
    await invalidateCachedLicense(() => redis.client, KEY, 2_000);
    expect((await oldBuildReads())?.isValid).toBe(false);
    expect((await read())?.isValid).toBe(false);
    // An old machine's slow reply, asked before the rotation, lands on the old name.
    await oldBuildWrites(valid(1_500));
    expect((await admit()).entry?.isValid).toBe(false);
    expect((await oldBuildReads())?.isValid).toBe(false);
  });

  test('an old machine whose lookup was in flight during a rotation cannot store its late "valid"', async () => {
    // No entry under either name when the old machine asked the website at 1_500.
    await invalidateCachedLicense(() => redis.client, KEY, 2_000);
    // The old build's write is this script on the old name alone: the call asked last wins.
    const late = valid(1_500);
    await redis.client.eval(WRITE_LICENSE_SCRIPT, [OLD, 'unused'], [JSON.stringify(late), '3600', '1500']);
    expect((await oldBuildReads())?.isValid).toBe(false);
    expect((await read())?.isValid).toBe(false);
  });

  test('a balance spent on an old machine caps the holds of a new one, and the other way round', async () => {
    await write(valid(1_000, 10));
    await oldBuildWrites(valid(2_000, 3));
    expect(await reserve(5_000, 10_000)).toEqual({ granted: false, holdMilli: 0, availableMilli: 3_000 });

    await write(valid(3_000, 1));
    expect((await oldBuildReads())?.credits).toBe(1);
  });

  test('a top-up is not held back by a lower entry left under the old name', async () => {
    await oldBuildWrites(valid(1_000, 1));
    await write(valid(2_000, 50));
    expect((await reserve(5_000, 50_000)).granted).toBe(true);
    expect((await admit(5_000)).entry?.credits).toBe(50);
  });

  test('neither name outlives the entry it came from', async () => {
    await oldBuildWrites(valid(1_000), 100);
    await admit();
    expect(Number(await redis.send('TTL', NEW))).toBeLessThanOrEqual(100);
    await write(valid(2_000));
    expect(Number(await redis.send('TTL', NEW))).toBeGreaterThan(3_500);
    expect(Number(await redis.send('TTL', OLD))).toBeGreaterThan(3_500);
    expect(await oldBuildReads()).toEqual(valid(2_000));
  });

  test('text that is not an entry under the old name changes nothing', async () => {
    await write(valid(1_000));
    await redis.send('SET', OLD, 'not json');
    expect((await admit()).entry).toEqual(valid(1_000));
  });

  test('sending the HASH of a key as an account key does not reach that key\'s entry', async () => {
    await write(valid(1_000));
    const hash = createHash('sha256').update(KEY).digest('hex');
    for (const guess of [hash, NEW]) {
      expect(await getCachedLicense(() => redis.client, guess)).toBeNull();
      expect((await admit(1_000, guess)).entry).toBeNull();
    }
  });
});
