import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import * as realRedis from '../lib/redis';
import { saveEnv } from '../test-support/env';

type CachedLicense = import('../lib/redis').CachedLicense;
type RateLimitBucket = import('../middleware/rate-limit').RateLimitBucket;
type RateLimitStore = import('../middleware/rate-limit').RateLimitStore;

const cachedLicenses = new Map<string, CachedLicense>();
const blockedIPs = new Set<string>();
let redisCalls = 0;

mock.module('../lib/redis', () => ({
  ...realRedis,
  isIPBlocked: async (ip: string) => {
    redisCalls += 1;
    return blockedIPs.has(ip);
  },
  getCachedLicense: async (key: string) => {
    redisCalls += 1;
    return cachedLicenses.get(key) ?? null;
  },
  cacheLicense: async (key: string, value: CachedLicense) => {
    redisCalls += 1;
    cachedLicenses.set(key, value);
  },
}));

const [
  { createWarmupRoute, warmupRoute },
  { RATE_LIMITS, setRateLimitStoreForTests },
  { drainBackgroundWork },
  { validateAuth },
] = await Promise.all([
  import('./warmup'),
  import('../middleware/rate-limit'),
  import('../lib/background-work'),
  import('../middleware/auth'),
]);

const originalFetch = globalThis.fetch;
const originalLog = console.log;
const restoreLicenseApiUrl = saveEnv('NEXTJS_LICENSE_API_URL');
let rateCalls: Array<{ bucket: RateLimitBucket; identifier: string }> = [];
let logLines: string[] = [];
const hits = new Map<string, number>();

const rateLimitStore: RateLimitStore = {
  async limit(bucket, identifier) {
    rateCalls.push({ bucket, identifier });
    const key = `${bucket}:${identifier}`;
    const count = hits.get(key) ?? 0;
    const success = count < RATE_LIMITS[bucket];
    if (success) hits.set(key, count + 1);
    return { success, reset: Date.now() + 60_000 };
  },
};

beforeEach(() => {
  cachedLicenses.clear();
  blockedIPs.clear();
  redisCalls = 0;
  rateCalls = [];
  logLines = [];
  hits.clear();
  setRateLimitStoreForTests(rateLimitStore);
  console.log = (...args: unknown[]) => { logLines.push(args.map(String).join(' ')); };
  globalThis.fetch = (async (input: RequestInfo | URL) => {
    throw new Error(`Unexpected fetch: ${String(input)}`);
  }) as unknown as typeof fetch;
});

afterEach(async () => {
  await drainBackgroundWork(1_000);
  setRateLimitStoreForTests(null);
  console.log = originalLog;
  globalThis.fetch = originalFetch;
  restoreLicenseApiUrl();
});

function makeApp(route = warmupRoute): Hono {
  const app = new Hono();
  app.on(['GET', 'HEAD'], '/warmup', route);
  return app;
}

function newKey(): string {
  return crypto.randomUUID();
}

describe('GET and HEAD /warmup', () => {
  test('a missing key returns 204 without any store call', async () => {
    const response = await makeApp().request('/warmup');

    expect(response.status).toBe(204);
    expect(response.headers.get('Cache-Control')).toBe('no-store');
    expect(await response.text()).toBe('');
    expect(rateCalls).toEqual([]);
    expect(redisCalls).toBe(0);
  });

  test('a key in the query is ignored', async () => {
    const response = await makeApp().request(`/warmup?account_key=${newKey()}`);

    expect(response.status).toBe(204);
    expect(rateCalls).toEqual([]);
    expect(redisCalls).toBe(0);
  });

  test('HEAD returns the same no-store 204 response', async () => {
    const response = await makeApp().request('/warmup', { method: 'HEAD' });

    expect(response.status).toBe(204);
    expect(response.headers.get('Cache-Control')).toBe('no-store');
    expect(await response.text()).toBe('');
    expect(rateCalls).toEqual([]);
  });

  test('returns 204 before the background lookup resolves', async () => {
    let markStarted!: () => void;
    let finishLookup!: () => void;
    const started = new Promise<void>((resolve) => { markStarted = resolve; });
    const pending = new Promise<void>((resolve) => { finishLookup = resolve; });
    const app = makeApp(createWarmupRoute(async () => {
      markStarted();
      await pending;
      return undefined;
    }));

    const response = await app.request('/warmup', {
      headers: { Authorization: `Bearer ${newKey()}` },
    });
    await started;

    expect(response.status).toBe(204);
    expect(await response.text()).toBe('');
    finishLookup();
    await drainBackgroundWork(1_000);
  });

  test('a miss checks the site once and leaves the next auth check on cache', async () => {
    const key = newKey();
    const ip = '203.0.113.42';
    let siteCalls = 0;
    globalThis.fetch = (async () => {
      siteCalls += 1;
      return Response.json({ valid: true, credits: 25 });
    }) as unknown as typeof fetch;

    const response = await makeApp().request('/warmup', {
      headers: {
        Authorization: `Bearer ${key}`,
        'Fly-Client-IP': ip,
        'X-HyperWhisper-Platform': 'macos',
        'X-HyperWhisper-Version': '9.1.0',
      },
    });
    await drainBackgroundWork(1_000);

    expect(response.status).toBe(204);
    expect(siteCalls).toBe(1);
    expect(rateCalls.map(({ bucket }) => bucket)).toEqual(['ip', 'license_lookup']);
    const auth = await validateAuth({ licenseKey: key, clientIP: ip });
    expect(auth.ok).toBe(true);
    expect(auth.diagnostics).toMatchObject({ source: 'cache', cacheHit: true });
    expect(siteCalls).toBe(1);
    expect(logLines).toHaveLength(1);
    expect(logLines[0]).toContain('warmup.license_checked');
    expect(logLines[0]).toContain('"clientPlatform":"macos"');
    expect(logLines[0]).toContain('"clientVersion":"9.1.0"');
    expect(logLines[0]).not.toContain(key);
  });

  test('a cached key does not call the site or log a lookup', async () => {
    const key = newKey();
    cachedLicenses.set(key, { isValid: true, credits: 25, cachedAt: 'cached' });

    const response = await makeApp().request('/warmup', {
      headers: { Authorization: `Bearer ${key}`, 'Fly-Client-IP': '203.0.113.43' },
    });
    await drainBackgroundWork(1_000);

    expect(response.status).toBe(204);
    expect(rateCalls.map(({ bucket }) => bucket)).toEqual(['ip']);
    expect(logLines).toEqual([]);
  });

  test('a bad key has the same response as a missing key', async () => {
    const goodKey = newKey();
    const badKey = newKey();
    globalThis.fetch = (async (_input: RequestInfo | URL, init?: RequestInit) => {
      const body = JSON.parse(String(init?.body)) as { license_key: string };
      return Response.json({ valid: body.license_key === goodKey, credits: 25 });
    }) as unknown as typeof fetch;
    const app = makeApp();
    const noKey = await app.request('/warmup');
    const withGoodKey = await app.request('/warmup', {
      headers: { Authorization: `Bearer ${goodKey}`, 'Fly-Client-IP': '203.0.113.44' },
    });
    const withBadKey = await app.request('/warmup', {
      headers: { Authorization: `Bearer ${badKey}`, 'Fly-Client-IP': '203.0.113.44' },
    });
    const noKeySnapshot = { status: noKey.status, headers: [...noKey.headers], body: await noKey.text() };
    const withGoodKeySnapshot = { status: withGoodKey.status, headers: [...withGoodKey.headers], body: await withGoodKey.text() };
    const withBadKeySnapshot = { status: withBadKey.status, headers: [...withBadKey.headers], body: await withBadKey.text() };
    await drainBackgroundWork(1_000);

    expect(withGoodKeySnapshot).toEqual(noKeySnapshot);
    expect(withBadKeySnapshot).toEqual(noKeySnapshot);
  });

  test('an over-limit or blocked IP does not reach auth', async () => {
    const overLimitIP = '203.0.113.45';
    for (let i = 0; i < RATE_LIMITS.ip; i += 1) {
      await rateLimitStore.limit('ip', overLimitIP);
    }
    const overLimit = await makeApp().request('/warmup', {
      headers: { Authorization: `Bearer ${newKey()}`, 'Fly-Client-IP': overLimitIP },
    });
    await drainBackgroundWork(1_000);
    expect(overLimit.status).toBe(204);
    expect(redisCalls).toBe(0);
    expect(rateCalls.at(-1)).toEqual({ bucket: 'ip', identifier: overLimitIP });

    const blockedIP = '203.0.113.46';
    blockedIPs.add(blockedIP);
    const blocked = await makeApp().request('/warmup', {
      headers: { Authorization: `Bearer ${newKey()}`, 'Fly-Client-IP': blockedIP },
    });
    await drainBackgroundWork(1_000);
    expect(blocked.status).toBe(204);
    expect(rateCalls.at(-1)).toEqual({ bucket: 'ip', identifier: blockedIP });
    expect(redisCalls).toBe(1);
    expect(logLines).toEqual([]);
  });

  test('a full licence lookup bucket still returns 204 without a site call', async () => {
    const key = newKey();
    const ip = '203.0.113.47';
    for (let i = 0; i < RATE_LIMITS.license_lookup; i += 1) {
      await rateLimitStore.limit('license_lookup', ip);
    }

    const response = await makeApp().request('/warmup', {
      headers: { Authorization: `Bearer ${key}`, 'Fly-Client-IP': ip },
    });
    await drainBackgroundWork(1_000);

    expect(response.status).toBe(204);
    expect(rateCalls.at(-1)).toEqual({ bucket: 'license_lookup', identifier: ip });
    expect(logLines).toHaveLength(1);
    expect(logLines[0]).toContain('rate_limit.rejected');
    expect(logLines[0]).not.toContain('warmup.license_checked');
  });

  test('a throwing lookup is contained by the background task', async () => {
    const unhandled: unknown[] = [];
    const onUnhandled = (reason: unknown) => { unhandled.push(reason); };
    process.on('unhandledRejection', onUnhandled);
    try {
      const response = await makeApp(createWarmupRoute(async () => {
        throw new Error('lookup failed');
      })).request('/warmup', { headers: { Authorization: `Bearer ${newKey()}` } });
      await drainBackgroundWork(1_000);

      expect(response.status).toBe(204);
      expect(unhandled).toEqual([]);
    } finally {
      process.off('unhandledRejection', onUnhandled);
    }
  });
});
