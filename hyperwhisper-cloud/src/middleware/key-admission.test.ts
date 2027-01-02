// Admission end to end: the real app, the real limiter, hold and licence-cache
// code, on one Redis client. The first half runs on a local redis-server
// (skipped without one) and pins the round trips as well as the rules; the
// second half fakes the client, for the failures a healthy Redis never gives.

import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { errors, type Redis } from '@upstash/redis';
import * as realRedis from '../lib/redis';
import * as core from '../lib/redis-core';
import { SMALL_UPLOAD_MAX_BYTES, audioMemoryGate, type AudioMemoryLease } from '../lib/audio-memory';
import { createUpstashCreditHoldStore } from '../lib/credit-hold-store';
import { holdKeys } from '../lib/credit-hold-store';
import { licenseCacheKey } from '../lib/license-cache-key';
import { redisServerPath, startTestRedis, type TestRedis } from '../test-support/redis-server';
import { pcm16Wav } from '../test-support/wav';
import { stubEnv } from '../test-support/env';

let client: Redis;
mock.module('../lib/redis', () => ({
  ...realRedis,
  redis: { get: () => client },
  isIPBlocked: (ip: string) => core.isIPBlocked(() => client, ip),
  getCachedLicense: (key: string) => core.getCachedLicense(() => client, key),
  cacheLicense: (key: string, license: core.CachedLicense, poolIssuedAtMs?: number) =>
    core.cacheLicense(() => client, key, license, undefined, poolIssuedAtMs),
}));

const { default: server } = await import('../index');
const { RATE_LIMITS, createUpstashRateLimitStore, keyIdentifier, setRateLimitStoreForTests } = await import('./rate-limit');
const { drainPendingHoldReleases, setCreditHoldStoreForTests } = await import('./credit-holds');
const { deductCredits, drainPendingDeductions } = await import('./credits');
const { forgetCreditPoolsForTests } = await import('./key-admission');

const KEY = 'HW-KEY-ADMISSION-FIXTURE';
const POOL = 'pool-id-0123456789abcdef';
const IP = '203.0.113.7';
const originalFetch = globalThis.fetch;
const realLog = console.log;
const realWarn = console.warn;
const realError = console.error;

let restoreEnv: Array<() => void> = [];
let logs: string[] = [];
/** Redis commands sent by the time the upstream was called. */
let commandsBeforeUpstream: string[] | undefined;
let sentCommands: () => string[] = () => [];
let upstream: () => Promise<Response>;
let siteLicense: { status: number; body: unknown };
let siteCalls: string[] = [];

function installStores(getClient: () => Redis, timeoutMs?: number): void {
  setRateLimitStoreForTests(createUpstashRateLimitStore(getClient, timeoutMs));
  setCreditHoldStoreForTests(createUpstashCreditHoldStore(getClient));
}

beforeEach(() => {
  logs = [];
  const capture = (...args: unknown[]) => { logs.push(args.map(String).join(' ')); };
  console.log = capture;
  console.warn = capture;
  console.error = capture;
  restoreEnv = [stubEnv('DEEPGRAM_API_KEY', 'test-deepgram'), stubEnv('CEREBRAS_API_KEY', 'test-cerebras')];
  commandsBeforeUpstream = undefined;
  siteCalls = [];
  siteLicense = { status: 200, body: { valid: true, credits: 100 } };
  upstream = async () => Response.json({
    metadata: { request_id: 'r', duration: 1 },
    results: { channels: [{ alternatives: [{ transcript: 'hello there', confidence: 1 }], detected_language: 'en' }] },
  });
  forgetCreditPoolsForTests();
  globalThis.fetch = (async (input: RequestInfo | URL) => {
    const url = String(input instanceof Request ? input.url : input);
    if (url.includes('/api/license/validate')) {
      siteCalls.push('validate');
      return Response.json(siteLicense.body, { status: siteLicense.status });
    }
    if (url.includes('/api/license/credits')) {
      siteCalls.push('credits');
      return Response.json({ credits_remaining: 99 });
    }
    if (url.includes('api.deepgram.com')) {
      commandsBeforeUpstream = [...sentCommands()];
      return upstream();
    }
    if (url.includes('api.cerebras.ai')) {
      commandsBeforeUpstream = [...sentCommands()];
      return Response.json({
        choices: [{ message: { role: 'assistant', content: 'Hello there.' }, finish_reason: 'stop' }],
        usage: { prompt_tokens: 10, completion_tokens: 5, total_tokens: 15 },
      });
    }
    throw new Error('unexpected fetch');
  }) as unknown as typeof fetch;
});

async function settle(): Promise<void> {
  await drainPendingDeductions(2_000);
  await drainPendingHoldReleases(2_000);
}

afterEach(async () => {
  await settle();
  setRateLimitStoreForTests(null);
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
  console.log = realLog;
  console.warn = realWarn;
  console.error = realError;
  for (const restore of restoreEnv) restore();
});

function transcribe(key = KEY, ip = IP): Promise<Response> {
  const audio = new Uint8Array(pcm16Wav(1));
  return server.fetch(new Request(`http://t.test/transcribe?account_key=${key}&language=en`, {
    method: 'POST',
    headers: { 'Fly-Client-IP': ip, 'Content-Type': 'audio/wav', 'Content-Length': String(audio.byteLength) },
    body: audio,
  })) as Promise<Response>;
}

function transcribeWithProviderHeader(provider: string, ip = IP): Promise<Response> {
  const audio = new Uint8Array(pcm16Wav(1));
  return server.fetch(new Request(`http://t.test/transcribe?account_key=${KEY}&language=en`, {
    method: 'POST',
    headers: {
      'Fly-Client-IP': ip,
      'Content-Type': 'audio/wav',
      'Content-Length': String(audio.byteLength),
      'X-STT-Provider': provider,
    },
    body: audio,
  })) as Promise<Response>;
}

function postProcess(key = KEY): Promise<Response> {
  const body = JSON.stringify({ text: 'hello there', prompt: 'fix it', account_key: key });
  return server.fetch(new Request('http://t.test/post-process', {
    method: 'POST',
    headers: { 'Fly-Client-IP': IP, 'Content-Type': 'application/json', 'Content-Length': String(body.length) },
    body,
  })) as Promise<Response>;
}

const entryOf = (extra: Record<string, unknown> = {}) => ({ isValid: true, credits: 100, cachedAt: 'x', ...extra });

describe.skipIf(!redisServerPath)('on a real Redis', () => {
  let redis: TestRedis;
  beforeAll(async () => { redis = await startTestRedis(); });
  afterAll(() => { redis?.stop(); });

  beforeEach(async () => {
    await redis.send('FLUSHALL');
    await redis.send('SCRIPT', 'FLUSH');
    client = redis.client;
    sentCommands = () => redis.commands;
    installStores(() => client);
    // Load every script once, as any earlier request on this database did.
    await cache(entryOf(), 'HW-WARM-UP-FIXTURE');
    await transcribe('HW-WARM-UP-FIXTURE', '203.0.113.99');
    await createUpstashRateLimitStore(() => client).limit('license_lookup', '203.0.113.99');
    await settle();
    redis.commands.length = 0;
    commandsBeforeUpstream = undefined;
    siteCalls = [];
  });

  async function cache(entry: unknown, key = KEY): Promise<void> {
    await redis.send('SET', licenseCacheKey(key), JSON.stringify(entry));
  }
  const holdFields = async (): Promise<string[]> => {
    const fields: string[] = [];
    for (const name of await redis.send('KEYS', 'credit_holds:*') as string[]) {
      fields.push(...await redis.send('HKEYS', name) as string[]);
    }
    return fields;
  };
  const keyCount = async (key = KEY): Promise<number> => {
    let sum = 0;
    for (const name of await redis.send('KEYS', `ratelimit:key:${keyIdentifier(key)}:*`) as string[]) {
      sum += Number(await redis.send('GET', name));
    }
    return sum;
  };
  const currentBucketKey = (bucket: 'ip' | 'key', identifier: string): string =>
    `ratelimit:${bucket}:${identifier}:${Math.floor(Date.now() / 60_000)}`;
  const ipCount = async (ip = IP): Promise<number> => Number(await redis.send('GET', currentBucketKey('ip', ip)) ?? 0);

  test('a site rollback drops only the rejected reference and the next charge uses the legacy format', async () => {
    restoreEnv.push(stubEnv('HYPERWHISPER_INTERNAL_SECRET', crypto.randomUUID()));
    const settlementRef = `${crypto.randomUUID()}.${'a'.repeat(64)}`;
    const entry = entryOf({ issuedAtMs: Date.now(), creditPoolId: POOL, expiresAtMs: Date.now() + 60_000 });
    await cache({ ...entry, settlementRef });
    await redis.send('EXPIRE', licenseCacheKey(KEY), '30');
    const fetchSite = globalThis.fetch;
    const charges: Record<string, unknown>[] = [];
    globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
      if (!String(input).includes('/api/license/credits')) return fetchSite(input, init);
      const body = JSON.parse(String(init?.body));
      charges.push(body);
      return body.license_key
        ? Response.json({ credits_remaining: 99 })
        : Response.json({ error: 'license_key is required' }, { status: 400 });
    }) as typeof fetch;

    expect((await transcribe()).status).toBe(200);
    await settle();
    expect(charges).toHaveLength(1);
    expect(charges[0]).toMatchObject({ admitted_key: KEY, settlement_ref: settlementRef });
    expect(await client.get<unknown>(licenseCacheKey(KEY))).toEqual(entry);
    const ttl = Number(await redis.send('TTL', licenseCacheKey(KEY)));
    expect(ttl).toBeGreaterThan(0);
    expect(ttl).toBeLessThanOrEqual(30);

    expect((await transcribe()).status).toBe(200);
    await settle();
    expect(charges).toHaveLength(2);
    expect(charges[1]).toMatchObject({ license_key: KEY });
    expect(charges[1]).not.toHaveProperty('idempotency_key');
  });

  test('a replay after revocation invalidates the key without raising a newer pool balance', async () => {
    restoreEnv.push(stubEnv('HYPERWHISPER_INTERNAL_SECRET', crypto.randomUUID()));
    const settlementRef = `${crypto.randomUUID()}.${'a'.repeat(64)}`;
    const onFailure = mock(() => {});
    let attempts = 0;
    globalThis.fetch = (async () => {
      if (++attempts === 1) {
        // Another charge lands between the lost reply and the revocation.
        await Bun.sleep(5);
        await core.cacheLicense(() => client, KEY, {
          isValid: true, credits: 60, creditPoolId: POOL, cachedAt: 'x', issuedAtMs: Date.now(),
        });
        throw new Error('reset');
      }
      return Response.json({ credits_remaining: 75, credit_pool_id: POOL }, {
        headers: { 'Idempotency-Replayed': 'true', 'X-Credit-Key-Rotated': 'true' },
      });
    }) as unknown as typeof fetch;
    await deductCredits(
      { identifier: KEY, licenseKey: KEY, credits: 100, settlementRef },
      0, {}, { exactCredits: 25, requestId: crypto.randomUUID(), onFailure },
    ).recorded;
    expect(attempts).toBe(2);
    expect(onFailure).not.toHaveBeenCalled();
    expect(await client.get(licenseCacheKey(KEY))).toMatchObject({ isValid: false });
    expect(await client.get(`credit_pool_balance:${POOL}`)).toMatchObject({ credits: 60 });
  });

  test('/transcribe with a cached licence: one admission trip before auth and the provider', async () => {
    logs.length = 0;
    await cache(entryOf());
    let duringCall: string[] = [];
    upstream = async () => {
      duringCall = await holdFields();
      return Response.json({
        metadata: { request_id: 'r', duration: 1 },
        results: { channels: [{ alternatives: [{ transcript: 'hello', confidence: 1 }], detected_language: 'en' }] },
      });
    };
    expect((await transcribe()).status).toBe(200);
    expect(commandsBeforeUpstream).toEqual(['EVALSHA', 'EVAL']);
    expect(siteCalls).toEqual(['credits']);
    expect(logs.filter((line) => line.includes('"event":"transcribe.ip_check_done"'))).toHaveLength(1);
    // One firm hold: the exact reservation replaced the admission's provisional one.
    expect(duringCall).toHaveLength(1);
    expect(duringCall[0]!.startsWith('p:')).toBe(false);
    expect(await keyCount()).toBe(1);
    await settle();
    expect(await holdFields()).toEqual([]);
    expect(siteCalls).toEqual(['credits']);
  });

  test('a full IP bucket returns 429 without touching the key bucket or a hold', async () => {
    logs.length = 0;
    await cache(entryOf());
    await redis.send('SET', currentBucketKey('ip', IP), String(RATE_LIMITS.ip));

    const response = await transcribe();
    expect(response.status).toBe(429);
    expect((await response.json() as { error: string }).error).toBe('Too many requests');
    expect(await keyCount()).toBe(0);
    expect(await holdFields()).toEqual([]);
    expect(logs.some((line) => line.includes('"event":"transcribe.request_start"'))).toBe(false);
  });

  test('a blocked IP returns the usual 403 without touching the key bucket or a hold', async () => {
    await cache(entryOf());
    await redis.send('SET', `ip_blocked:${IP}`, 'true');

    const response = await transcribe();
    expect(response.status).toBe(403);
    expect((await response.json() as { error: string }).error).toBe('Access denied');
    expect(await ipCount()).toBe(1);
    expect(await keyCount()).toBe(0);
    expect(await holdFields()).toEqual([]);
  });

  test('a bad provider checks only IP: full is 429, free is 400 and counted once', async () => {
    logs.length = 0;
    await redis.send('SET', currentBucketKey('ip', IP), String(RATE_LIMITS.ip));
    expect((await transcribeWithProviderHeader('not-a-provider')).status).toBe(429);
    expect(await keyCount()).toBe(0);
    expect(await holdFields()).toEqual([]);

    const freeIP = '203.0.113.8';
    const response = await transcribeWithProviderHeader('not-a-provider', freeIP);
    expect(response.status).toBe(400);
    expect(await ipCount(freeIP)).toBe(1);
    expect(await keyCount()).toBe(0);
    expect(await holdFields()).toEqual([]);
    expect(logs.filter((line) => line.includes('"event":"transcribe.ip_check_done"'))).toHaveLength(1);
  });

  test('a full key bucket still returns 429 and takes no hold', async () => {
    await cache(entryOf());
    await redis.send('SET', currentBucketKey('key', keyIdentifier(KEY)), String(RATE_LIMITS.key));

    const response = await transcribe();
    expect(response.status).toBe(429);
    expect(await ipCount()).toBe(1);
    expect(await keyCount()).toBe(RATE_LIMITS.key);
    expect(await holdFields()).toEqual([]);
  });

  // The gate reads whether there is room before it sends the admission script,
  // and the room can go to another request while that script runs.
  test.each([
    ['no room before the key check: its script takes no hold', false],
    ['the room is gone after the key check: the hold it took is given back', true],
  ])('/transcribe waiting for upload memory holds no credits: %s', async (_, roomBefore) => {
    await cache(entryOf());
    await Bun.sleep(20); // the warm-up's own room comes back a moment after its answer
    const others: AudioMemoryLease[] = [];
    for (let lease; (lease = audioMemoryGate.tryAcquire('deepgram', SMALL_UPLOAD_MAX_BYTES));) others.push(lease);
    const hasRoom = spyOn(audioMemoryGate, 'hasRoom').mockReturnValueOnce(roomBefore);
    try {
      let answered = false;
      const pending = transcribe().then((response) => { answered = true; return response; });
      const releases = () => redis.commands.filter((command) => command === 'EVAL').length;
      for (let i = 0; i < 100 && (await keyCount() === 0 || (roomBefore && releases() === 0)); i += 1) await Bun.sleep(5);
      await Bun.sleep(30);
      expect(await keyCount()).toBe(1);
      expect(await holdFields()).toEqual([]);
      expect(releases()).toBe(roomBefore ? 1 : 0);
      expect(answered).toBe(false);
      expect(commandsBeforeUpstream).toBeUndefined();

      others.pop()!.release();
      expect((await pending).status).toBe(200);
    } finally {
      hasRoom.mockRestore();
      for (const lease of others) lease.release();
    }
    await settle();
    expect(await holdFields()).toEqual([]);
    expect(siteCalls).toEqual(['credits']);
  });

  test('/post-process with a cached licence: two round trips before the provider', async () => {
    await cache(entryOf());
    expect((await postProcess()).status).toBe(200);
    expect(commandsBeforeUpstream).toEqual(['EVALSHA', 'EVAL', 'EVALSHA', 'EVAL']);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('a pooled key: one more trip on its first request, none after', async () => {
    await cache(entryOf({ creditPoolId: POOL }));
    let account: string[] = [];
    const answer = upstream;
    upstream = async () => {
      account = await redis.send('KEYS', 'credit_holds:*') as string[];
      return answer();
    };
    expect((await transcribe()).status).toBe(200);
    expect(commandsBeforeUpstream).toHaveLength(3);
    expect(account).toEqual([`credit_holds:pool:${POOL}`]);
    await settle();

    await cache(entryOf({ creditPoolId: POOL }));
    redis.commands.length = 0;
    expect((await transcribe()).status).toBe(200);
    expect(commandsBeforeUpstream).toHaveLength(2);
    expect(account).toEqual([`credit_holds:pool:${POOL}`]);
    expect(await keyCount()).toBe(2);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('no cached licence: the site is asked once, and the key is counted and held after it', async () => {
    siteLicense.body = { valid: true, credits: 100, credit_pool_id: POOL };
    expect((await transcribe()).status).toBe(200);
    expect(siteCalls[0]).toBe('validate');
    // Combined IP/cache miss, lookup limit, two cache writes, key count + hold, exact hold.
    expect(commandsBeforeUpstream).toEqual(['EVALSHA', 'EVALSHA', 'EVAL', 'EVAL', 'EVALSHA', 'EVAL', 'EVAL']);
    expect(await keyCount()).toBe(1);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('a key typed in lower case counts, holds and is cached as the stored key (#2938)', async () => {
    const typed = KEY.toLowerCase();
    siteLicense.body = { valid: true, credits: 100, matched_upper_case: true };
    let account: string[] = [];
    const answer = upstream;
    upstream = async () => {
      account = await redis.send('KEYS', 'credit_holds:*') as string[];
      return answer();
    };
    for (const key of [typed, typed, KEY]) {
      expect((await transcribe(key)).status).toBe(200);
      expect(account).toEqual([holdKeys(KEY).holds]);
      await settle();
    }
    // A site lookup for each typed one, none for the stored; one bucket, one licence entry.
    expect(siteCalls.filter((call) => call === 'validate')).toHaveLength(2);
    expect(await keyCount()).toBe(3);
    expect(await redis.send('EXISTS', licenseCacheKey(KEY))).toBe(1);
    expect(await redis.send('EXISTS', licenseCacheKey(typed))).toBe(0);
    expect(await holdFields()).toEqual([]);
  });

  test('two accounts whose keys differ only in case are charged and held apart, whichever is cached', async () => {
    const mixedCase = 'Hw-Key-Admission-Fixture';
    await cache(entryOf());
    const charged: string[] = [];
    const siteFetch = globalThis.fetch;
    globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('/api/license/credits')) {
        charged.push((JSON.parse(String(init?.body)) as { license_key: string }).license_key);
      }
      return siteFetch(input, init);
    }) as typeof fetch;
    let account: string[] = [];
    const answer = upstream;
    upstream = async () => {
      account = await redis.send('KEYS', 'credit_holds:*') as string[];
      return answer();
    };
    for (const key of [mixedCase, KEY, mixedCase]) {
      expect((await transcribe(key)).status).toBe(200);
      expect(account).toEqual([holdKeys(key).holds]);
      await settle();
    }
    expect(charged).toEqual([mixedCase, KEY, mixedCase]);
    expect(siteCalls.filter((call) => call === 'validate')).toHaveLength(1);
  });

  test('a blocked IP is refused after the IP trip alone', async () => {
    await cache(entryOf());
    await redis.send('SET', `ip_blocked:${IP}`, 'true');
    expect((await transcribe()).status).toBe(403);
    expect(redis.commands).toEqual(['EVALSHA']);
  });

  test('a refused key gets a 401, no bucket and no hold', async () => {
    await cache({ isValid: false, credits: 0, cachedAt: 'x' });
    expect((await transcribe()).status).toBe(401);
    expect(await keyCount()).toBe(0);
    expect(await holdFields()).toEqual([]);
    expect(siteCalls).toEqual([]);
  });

  test('a key the site refuses gets a 401, no bucket and no hold', async () => {
    siteLicense = { status: 400, body: { valid: false } };
    expect((await transcribe()).status).toBe(401);
    expect(await keyCount()).toBe(0);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('request 61 on one key is a 429 that holds nothing, across routes', async () => {
    await cache(entryOf());
    await redis.send('SET', `ratelimit:key:${keyIdentifier(KEY)}:${Math.floor(Date.now() / 60_000)}`, String(RATE_LIMITS.key));
    const limited = await transcribe();
    expect(limited.status).toBe(429);
    expect(Number(limited.headers.get('Retry-After'))).toBeGreaterThanOrEqual(1);
    expect((await postProcess()).status).toBe(429);
    expect(commandsBeforeUpstream).toBeUndefined();
    await settle();
    expect(await holdFields()).toEqual([]);
    expect(logs.some((line) => line.includes('rate_limit.rejected') && line.includes('"bucket":"key"'))).toBe(true);
  });

  test('a top-up replaces a cached zero and its refused reservation before transcription', async () => {
    await cache(entryOf({ credits: 0 }));
    siteLicense.body = { valid: true, credits: 500, credit_pool_id: POOL };
    const answer = upstream;
    let held = false;
    upstream = async () => {
      held = Boolean(await redis.send('EXISTS', holdKeys(`pool:${POOL}`, KEY).holds));
      return answer();
    };
    expect((await transcribe()).status).toBe(200);
    expect(held).toBe(true);
    await settle();
    expect(siteCalls).toEqual(['validate', 'credits']);
    expect(await holdFields()).toEqual([]);
  });

  test('a top-up can also replace a cached zero in the shared pool alone', async () => {
    await cache(entryOf({ creditPoolId: POOL }));
    await redis.send('SET', `credit_pool_balance:${POOL}`, JSON.stringify({ credits: 0 }));
    siteLicense.body = { valid: true, credits: 500, credit_pool_id: POOL };
    expect((await transcribe()).status).toBe(200);
    await settle();
    expect(siteCalls).toEqual(['validate', 'credits']);
    expect(await holdFields()).toEqual([]);
  });

  test('an empty shared pool is checked once before a live upgrade is refused', async () => {
    await cache(entryOf({ creditPoolId: POOL }));
    await redis.send('SET', `credit_pool_balance:${POOL}`, JSON.stringify({ credits: 0 }));
    siteLicense.body = { valid: true, credits: 0, credit_pool_id: POOL };
    const response = await server.fetch(new Request(`http://t.test/ws/streaming-deepgram?account_key=${KEY}`, {
      headers: { 'Fly-Client-IP': IP, Upgrade: 'websocket' },
    })) as Response;
    expect(response.status).toBe(402);
    expect(siteCalls).toEqual(['validate']);
    expect(await holdFields()).toEqual([]);
  });

  test('a fresh zero needs no second lookup', async () => {
    siteLicense.body = { valid: true, credits: 0 };
    expect((await transcribe()).status).toBe(402);
    expect(siteCalls).toEqual(['validate']);
  });

  test('a cached zero still empty at the site refreshes once across routes', async () => {
    siteLicense.body = { valid: true, credits: 0 };
    await cache(entryOf({ credits: 0 }));
    expect((await transcribe()).status).toBe(402);
    expect((await postProcess()).status).toBe(402);
    expect(siteCalls).toEqual(['validate']);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('credits other requests hold are refused with what is left', async () => {
    await cache(entryOf({ credits: 5 }));
    await redis.send('HSET', holdKeys(KEY).holds, 'other', '4500');
    await redis.send('ZADD', holdKeys(KEY).expiry, String(Date.now() + 60_000), 'other');
    redis.commands.length = 0;
    const response = await postProcess();
    expect(response.status).toBe(402);
    expect((await response.json() as { credits_remaining: number }).credits_remaining).toBe(0.5);
    // The admission script's refusal is the answer; it is not asked again.
    expect(redis.commands).toEqual(['EVALSHA', 'EVAL', 'EVALSHA', 'EVAL']);
    await settle();
    expect(await holdFields()).toEqual(['other']);
  });

  test('two keys of one pool cannot hold its balance twice', async () => {
    const keys = [`${KEY}-A`, `${KEY}-B`];
    for (const key of keys) await cache(entryOf({ credits: 1.5, creditPoolId: POOL }), key);
    // Learn the pool, so both holds are taken by the admission script.
    for (const key of keys) await postProcess(key);
    await settle();
    for (const key of keys) await cache(entryOf({ credits: 1.5, creditPoolId: POOL }), key);
    await redis.send('DEL', `credit_pool_balance:${POOL}`);
    const statuses = (await Promise.all(keys.map((key) => postProcess(key)))).map((response) => response.status);
    expect(statuses.sort()).toEqual([200, 402]);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('a provider failure releases the hold the admission took', async () => {
    await cache(entryOf());
    upstream = async () => new Response('no', { status: 400 });
    expect((await transcribe()).status).toBeGreaterThanOrEqual(400);
    await settle();
    expect(await holdFields()).toEqual([]);
  });

  test('an entry the script skips but auth accepts is still counted and held', async () => {
    // A JSON string holding the JSON: `getCachedLicense` parses it twice.
    await redis.send('SET', licenseCacheKey(KEY), JSON.stringify(JSON.stringify(entryOf())));
    expect((await postProcess()).status).toBe(200);
    expect(await keyCount()).toBe(1);
    expect(siteCalls).toEqual(['credits']);
  });

  test('/usage and the live upgrades count in the same buckets', async () => {
    siteLicense.body = { valid: true, credits: 0 };
    await cache(entryOf({ credits: 0 }));
    const usage = await server.fetch(new Request(`http://t.test/usage?account_key=${KEY}`, { headers: { 'Fly-Client-IP': IP } })) as Response;
    expect(usage.status).toBe(200);
    const upgrade = await server.fetch(new Request(`http://t.test/ws/streaming-deepgram?account_key=${KEY}`, {
      headers: { 'Fly-Client-IP': IP, Upgrade: 'websocket' },
    })) as Response;
    expect(upgrade.status).toBe(402);
    expect((await postProcess()).status).toBe(402);
    expect(await keyCount()).toBe(3);
    await redis.send('SET', `ip_blocked:${IP}`, 'true');
    const blocked = await server.fetch(new Request(`http://t.test/ws/streaming-deepgram?account_key=${KEY}`, {
      headers: { 'Fly-Client-IP': IP, Upgrade: 'websocket' },
    })) as Response;
    expect(blocked.status).toBe(403);
    expect(await blocked.text()).toBe('Access denied');
  });
});

describe('when Redis misbehaves', () => {
  interface Call { command: string; script?: string; keys: string[]; args: string[] }
  let calls: Call[];
  /** The answer to the key admission script. */
  let onAdmission: (call: Call) => Promise<unknown>;
  /** The answer to the ordered IP + transcribe admission script. */
  let onCombined: (call: Call) => Promise<unknown>;
  let onGet: (key: string) => Promise<unknown>;
  let onIp: () => Promise<unknown>;
  /** What the library's own IP script answers: [remaining, limit]. */
  let libraryIp: [number, number];

  beforeEach(() => {
    calls = [];
    onIp = async () => [119, null];
    libraryIp = [50, 120];
    onGet = async () => null;
    onAdmission = async () => [entryOf(), 59, null, null, null];
    onCombined = async () => ['admitted', 119, null, [entryOf(), 59, null, null, null]];
    client = {
      get: async (key: string) => {
        calls.push({ command: 'get', keys: [key], args: [] });
        return onGet(key);
      },
      evalsha: async (_sha: string, keys: string[], args: string[]) => {
        const call = { command: 'evalsha', keys, args };
        calls.push(call);
        if (keys.length === 9 && keys[0]?.startsWith('ratelimit:ip:')) return onCombined(call);
        if (keys.some((key) => key.startsWith('ip_blocked:'))) return onIp();
        if (keys.some((key) => key.startsWith('license_sha256:'))) return onAdmission(call);
        // The library's own script.
        return keys[0]?.startsWith('ratelimit:ip:') ? libraryIp : [50, 60];
      },
      eval: async (script: string, keys: string[], args: string[]) => {
        calls.push({ command: 'eval', script, keys, args });
        // A reservation has five keys; every other script here answers 1.
        return keys.length === 4 ? [1, Number(args[2]), 100_000] : 1;
      },
    } as unknown as Redis;
    sentCommands = () => calls.map((call) => call.command);
    installStores(() => client, 40);
  });

  const releases = () => calls.filter((call) => call.command === 'eval' && call.keys.length === 2 && call.args.length === 1);

  test('the IP check hanging past its deadline fails open, and the block entry is read by itself', async () => {
    onIp = () => new Promise(() => {});
    expect((await postProcess()).status).toBe(200);
    expect(calls.some((call) => call.command === 'get' && call.keys[0] === `ip_blocked:${IP}`)).toBe(true);
    expect(logs.some((line) => line.includes('rate_limit.unavailable') && line.includes('"reason":"timeout"'))).toBe(true);
  });

  test('the IP check failing fails open but a block still blocks', async () => {
    onIp = async () => { throw new Error('connection reset'); };
    onGet = async (key) => (key.startsWith('ip_blocked:') ? true : null);
    expect((await postProcess()).status).toBe(403);
    expect(logs.some((line) => line.includes('rate_limit.unavailable') && line.includes('"reason":"store_error"'))).toBe(true);
  });

  test('an IP script the database refuses leaves the limit on: the library counts instead', async () => {
    onIp = async () => { throw new errors.UpstashError('ERR script not allowed'); };
    expect((await postProcess()).status).toBe(200);
    expect(calls.some((call) => call.command === 'get' && call.keys[0] === `ip_blocked:${IP}`)).toBe(true);
    libraryIp = [-1, 120];
    expect((await postProcess()).status).toBe(429);
    expect(logs.some((line) => line.includes('ip_admission.unavailable'))).toBe(true);
  });

  test('a transcribe script error falls back to the separate IP and key steps', async () => {
    onCombined = async () => { throw new errors.UpstashError('ERR script not allowed'); };
    expect((await transcribe()).status).toBe(200);
    expect(calls.some((call) => call.keys.length === 9 && call.keys[0]?.startsWith('ratelimit:ip:'))).toBe(true);
    expect(calls.some((call) => call.keys.length === 3 && call.keys[0]?.startsWith('ratelimit:ip:'))).toBe(true);
    expect(calls.some((call) => call.keys.length === 6 && call.keys[0]?.startsWith('license_sha256:'))).toBe(true);
    expect(siteCalls).toEqual(['credits']);
  });

  test('a lost transcribe hold reply releases the possible hold before fallback', async () => {
    let lostHoldId = '';
    onCombined = async (call) => {
      lostHoldId = call.args[6]!;
      throw new TypeError('fetch failed after the script ran');
    };
    expect((await transcribe()).status).toBe(200);
    await settle();
    expect(lostHoldId).not.toBe('');
    expect(releases().some((call) => call.args[0] === lostHoldId)).toBe(true);
    expect(calls.some((call) => call.keys.length === 3 && call.keys[0]?.startsWith('ratelimit:ip:'))).toBe(false);
  });

  test('a slow full-IP answer fails open, then checks the key and the block separately', async () => {
    onCombined = async () => {
      await Bun.sleep(60);
      return ['ip_full', -1, false];
    };
    expect((await transcribe()).status).toBe(200);
    expect(calls.some((call) => call.command === 'get' && call.keys[0] === `ip_blocked:${IP}`)).toBe(true);
    expect(calls.some((call) => call.keys.length === 6 && call.keys[0]?.startsWith('license_sha256:'))).toBe(true);
    expect(logs.some((line) => line.includes('rate_limit.unavailable') && line.includes('"reason":"timeout"'))).toBe(true);
  });

  test('a slow key refusal in the combined script also fails open', async () => {
    onCombined = async () => {
      await Bun.sleep(60);
      return ['admitted', 119, null, [entryOf(), -1, null, null, null]];
    };
    expect((await transcribe()).status).toBe(200);
    expect(logs.some((line) => line.includes('"bucket":"key"') && line.includes('"reason":"timeout"'))).toBe(true);
  });

  test('an expired remembered full key runs one key-only admission and uses its licence read', async () => {
    const savedDateNow = Date.now;
    let now = savedDateNow();
    Date.now = () => now;
    try {
      const reset = (Math.floor(now / 60_000) + 1) * 60_000;
      const identifier = keyIdentifier(KEY);
      const store = createUpstashRateLimitStore(() => client, 40);
      setRateLimitStoreForTests(store);

      onAdmission = async () => [entryOf(), -1, null, null, null];
      expect((await store.admitKey!({ licenseKey: KEY, identifier }))?.verdict?.success).toBe(false);

      calls.length = 0;
      onAdmission = async () => [entryOf(), 59, null, null, null];
      onCombined = async (call) => {
        await Bun.sleep(1);
        expect(call.args[10]).toBe('1');
        now = reset + 1;
        return ['key_known_full', 119, null];
      };

      expect((await transcribe()).status).toBe(200);
      expect(calls.filter((call) => call.keys.length === 9 && call.keys[0]?.startsWith('ratelimit:ip:'))).toHaveLength(1);
      const keyChecks = calls.filter((call) => call.keys.length === 6 && call.keys[0]?.startsWith('license_sha256:'));
      expect(keyChecks).toHaveLength(1);
      expect(siteCalls).toEqual(['credits']);
    } finally {
      Date.now = savedDateNow;
    }
  });

  test('a Redis outage fails open for IP and key limits', async () => {
    onCombined = async () => { throw new TypeError('fetch failed'); };
    onIp = async () => { throw new TypeError('fetch failed'); };
    onAdmission = async () => { throw new TypeError('fetch failed'); };
    onGet = async (key) => key.startsWith('license_sha256:') ? entryOf() : null;
    expect((await transcribe()).status).toBe(200);
    expect(logs.some((line) => line.includes('rate_limit.unavailable') && line.includes('"failOpen":true'))).toBe(true);
  });

  test('a refusal slower than the limiter deadline is served, auth and hold still checked', async () => {
    onAdmission = async () => {
      await Bun.sleep(60);
      return [entryOf(), -1, null, null, null];
    };
    expect((await postProcess()).status).toBe(200);
    // The script held nothing for a key it refused, so the hold is its own call.
    expect(calls.filter((call) => call.command === 'eval' && call.keys.length === 4)).toHaveLength(1);
    expect(logs.some((line) => line.includes('"bucket":"key"') && line.includes('"reason":"timeout"'))).toBe(true);
  });

  test('a script the database refuses: the separate commands decide, and the licence cache still works', async () => {
    onAdmission = async () => { throw new errors.UpstashError('ERR script not allowed'); };
    onGet = async (key) => (key.startsWith('license_sha256:') ? entryOf() : null);
    expect((await postProcess()).status).toBe(200);
    expect(siteCalls).toEqual(['credits']);
    expect(calls.some((call) => call.command === 'evalsha' && call.keys[0]?.startsWith('ratelimit:key:'))).toBe(true);
    expect(calls.filter((call) => call.command === 'eval' && call.keys.length === 4)).toHaveLength(1);
  });

  test('a hold answer of the wrong shape: the licence cache still decides, and the possible hold is released', async () => {
    onAdmission = async () => [entryOf(), 59, 'x', 'y', 'z'];
    onGet = async (key) => (key.startsWith('license_sha256:') ? entryOf() : null);
    expect((await postProcess()).status).toBe(200);
    await settle();
    expect(siteCalls).toEqual(['credits']);
    const holdId = calls.find((call) => call.keys.some((key) => key.startsWith('license_sha256:')) && call.command === 'evalsha')!.args[5]!;
    expect(releases().some((call) => call.args[0] === holdId)).toBe(true);
  });

  test('a dead connection: the licence API decides, once, and the possible hold is released', async () => {
    let admissions = 0;
    onAdmission = async () => { admissions += 1; throw new TypeError('fetch failed'); };
    expect((await postProcess()).status).toBe(200);
    await settle();
    expect(admissions).toBe(1);
    expect(siteCalls[0]).toBe('validate');
    const holdId = calls.find((call) => call.keys.some((key) => key.startsWith('license_sha256:')) && call.command === 'evalsha')!.args[5]!;
    expect(releases().some((call) => call.args[0] === holdId)).toBe(true);
    expect(logs.join('\n')).not.toContain(KEY);
  });

  test('a dead connection and a dead licence API fail closed', async () => {
    onAdmission = async () => { throw new TypeError('fetch failed'); };
    siteLicense = { status: 503, body: {} };
    expect((await postProcess()).status).toBe(503);
  });

  test('a hold granted for a key auth then refuses is released', async () => {
    // Not an answer the script gives; auth is still the one that decides.
    onAdmission = async (call) => [{ isValid: false, credits: 0, cachedAt: 'x' }, 59, 1, 1000, 1000, call.args[5]];
    expect((await postProcess()).status).toBe(401);
    await settle();
    expect(releases()).toHaveLength(1);
  });
});
