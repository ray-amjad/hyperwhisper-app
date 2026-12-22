import { afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import {
  DEFAULT_API_BASE_URL,
  RESERVATION_FALLBACK_BYTES_PER_SECOND,
} from '../lib/constants';
import { creditsForCost } from '../lib/cost-calculator';
import type { AuthContext } from './auth';
import { stubEnv } from '../test-support/env';
import { CHARGE_BODY_MAX_BYTES } from '../lib/charge-body';

const originalFetch = globalThis.fetch;
const originalConsoleWarn = console.warn;
let restoreLicenseApiUrl: () => void;

type CachedLicense = { isValid: boolean; credits: number; cachedAt: string; issuedAtMs?: number };
const cacheWrites: Array<{ licenseKey: string; license: CachedLicense }> = [];
// What `getCachedLicense` reads back, so a charge's cache write can be followed
// through to the next request's `validateAuth`.
const cachedLicenses = new Map<string, CachedLicense>();
type CacheLicense = (licenseKey: string, license: CachedLicense) => Promise<void>;
const defaultCacheLicense: CacheLicense = async (licenseKey, license) => {
  cacheWrites.push({ licenseKey, license });
  cachedLicenses.set(licenseKey, license);
};
let cacheLicenseImplementation: CacheLicense = defaultCacheLicense;

mock.module('../lib/redis', () => ({
  redis: { get: () => { throw new Error('redis client should not be constructed in this test'); } },
  isIPBlocked: async () => false,
  getCachedLicense: async (licenseKey: string) => cachedLicenses.get(licenseKey) ?? null,
  cacheLicense: (licenseKey: string, license: CachedLicense) => (
    cacheLicenseImplementation(licenseKey, license)
  ),
}));

const { estimateAudioSecondsFromSize } = await import('../lib/audio-duration');
const {
  validateCredits,
  deductCredits,
  drainPendingDeductions,
  logDeductionFailure,
  networkErrorCode,
} = await import('./credits');
const { getCachedLicense } = await import('../lib/redis');
const { validateAuth } = await import('./auth');

function auth(credits: number): AuthContext {
  return { identifier: 'lic_test', credits, licenseKey: 'lic_test' };
}

interface BillingRequest {
  url: string;
  init?: RequestInit;
}

function captureFetch(response: () => Response | Promise<Response>): BillingRequest[] {
  const requests: BillingRequest[] = [];
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
    requests.push({ url: String(input), init });
    return response();
  }) as unknown as typeof fetch;
  return requests;
}

function captureWarnings(): unknown[][] {
  const warnings: unknown[][] = [];
  console.warn = mock((...args: unknown[]) => {
    warnings.push(args);
  }) as typeof console.warn;
  return warnings;
}

function expectBillingPost(
  requests: BillingRequest[],
  expectedAmount: number,
  expectedMetadata: Record<string, unknown>,
  expectedUrl = `${DEFAULT_API_BASE_URL}/api/license/credits`,
): void {
  expect(requests).toHaveLength(1);
  const request = requests[0];
  expect(request).toBeDefined();
  expect(request?.url).toBe(expectedUrl);
  expect(request?.init?.method).toBe('POST');
  expect(request?.init?.headers).toEqual({ 'Content-Type': 'application/json' });
  expect(request?.init?.signal).toBeInstanceOf(AbortSignal);
  expect(JSON.parse(String(request?.init?.body))).toEqual({
    license_key: 'lic_test',
    amount: expectedAmount,
    metadata: expectedMetadata,
  });
}

async function waitFor(condition: () => boolean | Promise<boolean>, timeoutMs = 1000): Promise<void> {
  const deadline = performance.now() + timeoutMs;
  while (!(await condition())) {
    if (performance.now() >= deadline) {
      throw new Error(`Condition was not met within ${timeoutMs}ms`);
    }
    await new Promise<void>((resolve) => setTimeout(resolve, 1));
  }
}

async function expectNoPendingDeductions(): Promise<void> {
  let pendingCount = -1;
  await waitFor(async () => {
    pendingCount = await drainPendingDeductions(0);
    return pendingCount === 0;
  });
  expect(pendingCount).toBe(0);
}

beforeEach(() => {
  restoreLicenseApiUrl = stubEnv('NEXTJS_LICENSE_API_URL', undefined);
});

afterEach(async () => {
  await drainPendingDeductions(2000);
  cacheWrites.length = 0;
  cachedLicenses.clear();
  cacheLicenseImplementation = defaultCacheLicense;
  globalThis.fetch = originalFetch;
  console.warn = originalConsoleWarn;
  restoreLicenseApiUrl();
});

// One minute at the size-only reservation rate (8 kbps).
const ONE_MINUTE_BYTES = 60 * RESERVATION_FALLBACK_BYTES_PER_SECOND;

describe('estimateAudioSecondsFromSize', () => {
  test('converts bytes to seconds at the 8 kbps reservation rate', () => {
    expect(estimateAudioSecondsFromSize(ONE_MINUTE_BYTES)).toBe(60);
    expect(estimateAudioSecondsFromSize(ONE_MINUTE_BYTES / 2)).toBe(30);
  });

  test('floors at the 10-second minimum for tiny or zero uploads', () => {
    expect(estimateAudioSecondsFromSize(0)).toBe(10);
    expect(estimateAudioSecondsFromSize(1_000)).toBe(10);
  });

  // #2483: at the old 64 kbps an hour of 8 kbps Opus (3.6 MB) reserved 450 s,
  // so a 30-credit balance passed the preflight for ~100 credits of audio.
  test('an hour of 8 kbps audio is estimated as at least an hour', () => {
    const oneHourAt8kbps = (8_000 / 8) * 3600;
    expect(estimateAudioSecondsFromSize(oneHourAt8kbps)).toBeGreaterThanOrEqual(3600);
  });
});

describe('validateCredits', () => {
  test('allows a request when the balance covers the estimate exactly', async () => {
    const result = await validateCredits(auth(5), 5);
    expect(result.ok).toBe(true);
  });

  test('rejects a request when the balance is short, with a 402 and the shortfall in the body', async () => {
    const result = await validateCredits(auth(4.9), 5);
    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(402);
      const body = await result.response.json() as { credits_remaining: number };
      expect(body.credits_remaining).toBe(4.9);
    }
  });

  test('rounds the balance to the nearest tenth before comparing, so 5.04 cannot cover a 5.05 estimate', async () => {
    const result = await validateCredits(auth(5.04), 5.05);
    expect(result.ok).toBe(false);
  });
});

describe('deductCredits / drainPendingDeductions', () => {
  test('drainPendingDeductions returns 0 immediately when nothing is in flight', async () => {
    const drained = await drainPendingDeductions(1000);
    expect(drained).toBe(0);
  });

  test('deductCredits records usage against the license API and resolves the charged credits', async () => {
    process.env.NEXTJS_LICENSE_API_URL = 'https://licenses.example.test///';
    const requests = captureFetch(() => (
      Response.json({ credits_remaining: 12.3, credits_deducted: 1.2 })
    ));

    const costUsd = 0.05;
    const metadata = { provider: 'test-provider' };
    const creditsUsed = await deductCredits(auth(20), costUsd, metadata).recorded;

    expect(creditsUsed).toBe(creditsForCost(costUsd));
    expectBillingPost(
      requests,
      creditsForCost(costUsd),
      { provider: 'test-provider' },
      'https://licenses.example.test/api/license/credits',
    );
    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 12.3 });
    await expectNoPendingDeductions();
  });

  // CTF #1b: a 17,016-byte body was refused at the licence API's 16 KB limit and
  // the charge never landed. Whatever the metadata holds, the body stays bounded
  // and the amount is the one priced for the request.
  test('a charge with a huge mode and language sends a bounded body for the same amount', async () => {
    const requests = captureFetch(() => (
      Response.json({ credits_remaining: 12.3, credits_deducted: 1.2 })
    ));
    const warnings = captureWarnings();

    const costUsd = 0.05;
    const huge = '語'.repeat(6_000);
    const creditsUsed = await deductCredits(auth(20), costUsd, {
      audio_duration_seconds: 30,
      transcription_cost_usd: costUsd,
      language: huge,
      mode: huge,
      endpoint: '/transcribe',
      stt_provider: 'Deepgram',
    }).recorded;

    expect(creditsUsed).toBe(creditsForCost(costUsd));
    expect(requests).toHaveLength(1);
    const body = String(requests[0]?.init?.body);
    expect(new TextEncoder().encode(body).length).toBeLessThanOrEqual(CHARGE_BODY_MAX_BYTES);
    const sent = JSON.parse(body) as { license_key: string; amount: number; metadata: Record<string, unknown> };
    expect(sent.license_key).toBe('lic_test');
    expect(sent.amount).toBe(creditsForCost(costUsd));
    expect(sent.metadata).toMatchObject({ endpoint: '/transcribe', stt_provider: 'Deepgram', metadata_truncated: true });
    const truncationLine = warnings.find(([line]) => String(line).includes('credits.charge_metadata_truncated'));
    expect(truncationLine).toBeDefined();
    expect(String(truncationLine?.[0])).not.toContain('語');
    await expectNoPendingDeductions();
  });

  test('the cache rewrite after a charge is stamped with the time taken BEFORE the charge went out (#2026)', async () => {
    const pool = 'f'.repeat(64);
    const clock = spyOn(Date, 'now').mockReturnValue(1_000);
    try {
      captureFetch(() => {
        // The reply arrives later: a stamp taken after the fetch reads 9000.
        clock.mockReturnValue(9_000);
        return Response.json({ credits_remaining: 8, credit_pool_id: pool });
      });

      await deductCredits(auth(20), 0.05, { provider: 'test-provider' }).recorded;

      expect(cacheWrites).toHaveLength(1);
      expect(cacheWrites[0]?.license).toMatchObject({ credits: 8, creditPoolId: pool, issuedAtMs: 1_000 });
    } finally {
      clock.mockRestore();
    }
    await expectNoPendingDeductions();
  });

  test('the cache rewrite after a charge caches the credit pool id the reply names (#2026)', async () => {
    const pool = 'f'.repeat(64);
    captureFetch(() => Response.json({ credits_remaining: 8, credit_pool_id: pool }));

    // A key whose cache predates the pool: the charge's reply supplies it.
    await deductCredits(auth(20), 0.05, { provider: 'test-provider' }).recorded;

    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 8, creditPoolId: pool });
    await expectNoPendingDeductions();
  });

  test('the reply\'s pool id replaces a stale one in the auth context (#2026)', async () => {
    const rotated = 'a'.repeat(64);
    captureFetch(() => Response.json({ credits_remaining: 8, credit_pool_id: rotated }));
    const stale: AuthContext = { ...auth(20), creditPoolId: 'f'.repeat(64) };

    await deductCredits(stale, 0.05, { provider: 'test-provider' }).recorded;

    expect(cacheWrites[0]?.license).toMatchObject({ creditPoolId: rotated });
    await expectNoPendingDeductions();
  });

  test('a reply with no (or a malformed) pool id caches none, whatever auth carried (#2026)', async () => {
    for (const creditPoolId of [undefined, 'not a pool id!']) {
      cacheWrites.length = 0;
      captureFetch(() => Response.json({ credits_remaining: 8, credit_pool_id: creditPoolId }));
      const stale: AuthContext = { ...auth(20), creditPoolId: 'f'.repeat(64) };

      await deductCredits(stale, 0.05, { provider: 'test-provider' }).recorded;

      expect(cacheWrites).toHaveLength(1);
      expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 8 });
      expect(cacheWrites[0]?.license).not.toHaveProperty('creditPoolId');
    }
    await expectNoPendingDeductions();
  });

  test('deductCredits bills the current 0.1 credit minimum when provider cost is zero', async () => {
    const requests = captureFetch(() => Response.json({ credits_remaining: 19.9 }));
    const metadata = { provider: 'zero-cost-provider' };

    expect(creditsForCost(0)).toBe(0.1);

    const creditsUsed = await deductCredits(auth(20), 0, metadata).recorded;

    expect(creditsUsed).toBe(0.1);
    expectBillingPost(requests, 0.1, { provider: 'zero-cost-provider' });
    expect(cacheWrites[0]?.license.credits).toBe(19.9);
    await expectNoPendingDeductions();
  });

  const responseErrorCases = [
    {
      label: 'a successful response has malformed JSON',
      response: () => (
        new Response('{malformed-json', {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      ),
      provider: 'malformed-success-provider',
      warning: 'POST /api/license/credits network error',
      warningDetails: { error: expect.stringMatching(/json|unexpected|expected.*(?:property|identifier)/i) },
    },
    {
      label: 'a 503 response has a non-JSON body',
      response: () => (
        new Response('synthetic service failure', {
          status: 503,
          headers: { 'Content-Type': 'text/plain' },
        })
      ),
      provider: 'non-json-failure-provider',
      warning: 'POST /api/license/credits failed',
      warningDetails: { status: 503, error: 'Unknown error', creditsUsed: creditsForCost(0.05) },
    },
  ];

  for (const { label, response, provider, warning, warningDetails } of responseErrorCases) {
    test(`deductCredits resolves without a cache write when ${label}`, async () => {
      const requests = captureFetch(response);
      const warnings = captureWarnings();
      const costUsd = 0.05;
      const metadata = { provider };

      const creditsUsed = await deductCredits(auth(20), costUsd, metadata).recorded;

      expect(creditsUsed).toBe(creditsForCost(costUsd));
      expectBillingPost(requests, creditsForCost(costUsd), { provider });
      expect(cacheWrites).toHaveLength(0);
      expect(warnings).toHaveLength(1);
      expect(warnings[0]?.[0]).toBe(warning);
      expect(warnings[0]?.[1]).toEqual(warningDetails);
      await expectNoPendingDeductions();
    });
  }

  for (const status of [429, 500]) {
    test(`deductCredits sends the billing POST and removes it from in-flight tracking after an HTTP ${status} failure`, async () => {
      const requests = captureFetch(() => (
        Response.json({ error: 'synthetic upstream failure' }, { status })
      ));
      const warnings = captureWarnings();

      const costUsd = 0.05;
      const metadata = { provider: 'http-failure-provider' };
      await deductCredits(auth(20), costUsd, metadata).recorded;

      expectBillingPost(requests, creditsForCost(costUsd), { provider: 'http-failure-provider' });
      expect(cacheWrites).toHaveLength(0);
      expect(warnings).toEqual([[
        'POST /api/license/credits failed',
        {
          status,
          error: 'synthetic upstream failure',
          creditsUsed: creditsForCost(costUsd),
        },
      ]]);
      await expectNoPendingDeductions();
    });
  }

  test('deductCredits sends the billing POST and removes it from in-flight tracking after a network rejection', async () => {
    const requests = captureFetch(() => {
      throw new Error('synthetic connection reset');
    });
    const warnings = captureWarnings();

    const costUsd = 0.05;
    const metadata = { provider: 'network-failure-provider' };
    await deductCredits(auth(20), costUsd, metadata).recorded;

    expectBillingPost(requests, creditsForCost(costUsd), { provider: 'network-failure-provider' });
    expect(cacheWrites).toHaveLength(0);
    expect(warnings).toEqual([[
      'POST /api/license/credits network error',
      { error: 'synthetic connection reset' },
    ]]);
    await expectNoPendingDeductions();
  });

  const keyRefusals = ['License is revoked', 'License is refunded', 'License key not found'];

  for (const error of keyRefusals) {
    test(`a 400 "${error}" caches the key as invalid, so the next request is refused from the cache (#1899)`, async () => {
      cachedLicenses.set('lic_test', { isValid: true, credits: 20, cachedAt: new Date().toISOString() });
      const requests = captureFetch(() => Response.json({ error }, { status: 400 }));
      captureWarnings();
      const failures: unknown[] = [];

      const creditsUsed = await deductCredits(auth(20), 0.05, { provider: 'p' }, {
        onFailure: (failure) => failures.push(failure),
      }).recorded;

      expect(creditsUsed).toBe(creditsForCost(0.05));
      expectBillingPost(requests, creditsForCost(0.05), { provider: 'p' });
      // Still reported as a dropped charge (#820).
      expect(failures).toEqual([{ kind: 'http', status: 400 }]);
      expect(await getCachedLicense('lic_test')).toMatchObject({ isValid: false, credits: 0 });

      globalThis.fetch = mock(async () => {
        throw new Error('validateAuth must answer from the cache');
      }) as unknown as typeof fetch;
      const next = await validateAuth({ licenseKey: 'lic_test' });
      expect(next.ok).toBe(false);
      expect(next.diagnostics.outcome).toBe('cached_invalid');
      await expectNoPendingDeductions();
    });
  }

  // The per-key entry keeps whichever site call was ASKED last (#1899): the
  // ordering itself is `cacheLicense`'s (`WRITE_LICENSE_SCRIPT`, run on a real
  // redis-server in `lib/redis-core.test.ts`). What a charge owes it is the
  // stamp: the time the charge was SENT, not when its reply came back.
  for (const { label, respond } of [
    { label: 'a refusal', respond: () => Response.json({ error: 'License is revoked' }, { status: 400 }) },
    { label: 'a success', respond: () => Response.json({ credits_remaining: 12 }) },
  ]) {
    test(`${label} is cached stamped with when the charge was sent, not when its reply came back (#1899)`, async () => {
      let sentAtMs = 0;
      let repliedAtMs = 0;
      captureFetch(async () => {
        sentAtMs = Date.now();
        await Bun.sleep(25);
        repliedAtMs = Date.now();
        return respond();
      });
      captureWarnings();

      await deductCredits(auth(20), 0.05, { provider: 'p' }).recorded;

      expect(cacheWrites).toHaveLength(1);
      const issuedAtMs = cacheWrites[0]?.license.issuedAtMs;
      expect(typeof issuedAtMs).toBe('number');
      expect(issuedAtMs!).toBeLessThanOrEqual(sentAtMs);
      expect(issuedAtMs!).toBeLessThan(repliedAtMs);
      await expectNoPendingDeductions();
    });
  }

  test('a success reply to a charge asked after an older refusal re-validates the key (#1899)', async () => {
    cachedLicenses.set('lic_test', { isValid: false, credits: 0, cachedAt: new Date().toISOString(), issuedAtMs: Date.now() - 60_000 });
    captureFetch(() => Response.json({ credits_remaining: 12 }));

    await deductCredits(auth(20), 0.05, { provider: 'p' }).recorded;

    expect(await getCachedLicense('lic_test')).toMatchObject({ isValid: true, credits: 12 });
    await expectNoPendingDeductions();
  });

  const nonKeyFailures: Array<{ label: string; respond: () => Response }> = [
    { label: 'a 503', respond: () => Response.json({ error: 'License is revoked' }, { status: 503 }) },
    { label: 'a 429', respond: () => Response.json({ error: 'Too many requests' }, { status: 429 }) },
    { label: 'a 409 retry', respond: () => Response.json({ error: 'Failed to deduct credits. Please retry.' }, { status: 409 }) },
    { label: 'a 400 about the amount', respond: () => Response.json({ error: 'amount must be a finite positive number' }, { status: 400 }) },
    { label: 'a 400 with no error text', respond: () => new Response('nope', { status: 400 }) },
  ];

  for (const { label, respond } of nonKeyFailures) {
    test(`${label} leaves a valid cached entry unchanged (#1899)`, async () => {
      const cached = { isValid: true, credits: 20, cachedAt: new Date().toISOString() };
      cachedLicenses.set('lic_test', cached);
      captureFetch(respond);
      captureWarnings();

      await deductCredits(auth(20), 0.05, { provider: 'p' }).recorded;

      expect(cacheWrites).toHaveLength(0);
      expect(await getCachedLicense('lic_test')).toEqual(cached);
      const next = await validateAuth({ licenseKey: 'lic_test' });
      expect(next.ok).toBe(true);
      expect(next.diagnostics.outcome).toBe('accepted');
      await expectNoPendingDeductions();
    });
  }

  const onFailureCases: Array<{ label: string; respond: () => Response; expected: unknown }> = [
    {
      label: 'an HTTP 503',
      respond: () => Response.json({ error: 'synthetic outage' }, { status: 503 }),
      expected: [[{ kind: 'http', status: 503 }, creditsForCost(0.05)]],
    },
    {
      label: 'a network rejection',
      respond: () => { throw new Error('synthetic connection reset'); },
      expected: [[{
        kind: 'network',
        error: 'synthetic connection reset',
        chargeElapsedMs: expect.any(Number),
        errorCode: 'Error',
        region: expect.any(String),
      }, creditsForCost(0.05)]],
    },
    { label: 'an accepted write', respond: () => Response.json({ credits_remaining: 3 }), expected: [] },
    {
      // The license API accepted the charge; only the balance read failed.
      label: 'an accepted write with a malformed body',
      respond: () => new Response('{malformed-json', { status: 200 }),
      expected: [],
    },
  ];

  for (const { label, respond, expected } of onFailureCases) {
    test(`deductCredits onFailure reports ${label} without changing the resolved credits`, async () => {
      const requests = captureFetch(respond);
      captureWarnings();
      const failures: unknown[] = [];

      const creditsUsed = await deductCredits(auth(20), 0.05, { provider: 'p' }, {
        // The second argument is the charge that was not recorded (#820).
        onFailure: (failure, creditsNotRecorded) => failures.push([failure, creditsNotRecorded]),
      }).recorded;

      expect(creditsUsed).toBe(creditsForCost(0.05));
      expectBillingPost(requests, creditsForCost(0.05), { provider: 'p' });
      expect(failures).toEqual(expected as unknown[]);
      await expectNoPendingDeductions();
    });
  }

  test('deductCredits ignores an onFailure callback that throws', async () => {
    captureFetch(() => Response.json({ error: 'synthetic outage' }, { status: 503 }));
    captureWarnings();

    const creditsUsed = await deductCredits(auth(20), 0.05, {}, {
      onFailure: () => { throw new Error('reporter broke'); },
    }).recorded;

    expect(creditsUsed).toBe(creditsForCost(0.05));
    await expectNoPendingDeductions();
  });

  const unusableBalances: Array<{ label: string; body: Record<string, unknown> }> = [
    { label: 'missing', body: {} },
    { label: 'non-numeric', body: { credits_remaining: '12.3' } },
  ];

  for (const { label, body } of unusableBalances) {
    test(`deductCredits records usage but does not replace the cached balance when credits_remaining is ${label}`, async () => {
      const requests = captureFetch(() => Response.json(body));

      const costUsd = 0.05;
      const metadata = { provider: `${label}-balance-provider` };
      const creditsUsed = await deductCredits(auth(20), costUsd, metadata).recorded;

      expect(creditsUsed).toBe(creditsForCost(costUsd));
      expectBillingPost(requests, creditsForCost(costUsd), { provider: `${label}-balance-provider` });
      expect(cacheWrites).toHaveLength(0);
      await expectNoPendingDeductions();
    });
  }

  test('drainPendingDeductions waits for a pending Redis cache write before returning', async () => {
    captureFetch(() => Response.json({ credits_remaining: 8 }));
    let resolveCacheWrite!: () => void;
    const cacheWritePending = new Promise<void>((resolve) => {
      resolveCacheWrite = resolve;
    });
    let cacheWriteStarted = false;
    cacheLicenseImplementation = async (licenseKey, license) => {
      cacheWriteStarted = true;
      await cacheWritePending;
      cacheWrites.push({ licenseKey, license });
    };

    // Fire-and-forget, like real call sites do (they don't await deductCredits on the response path).
    const deduction = deductCredits(auth(20), 0.05, {});

    try {
      await waitFor(() => cacheWriteStarted);
      let drainSettled = false;
      const drain = drainPendingDeductions(2000).then((pendingCount) => {
        drainSettled = true;
        return pendingCount;
      });
      await new Promise<void>((resolve) => setTimeout(resolve, 0));

      expect(drainSettled).toBe(false);
      resolveCacheWrite();
      expect(await drain).toBe(1);
      expect(cacheWrites).toHaveLength(1);
    } finally {
      resolveCacheWrite();
      await Promise.allSettled([deduction.recorded]);
    }
  });

  test('drainPendingDeductions times out on a pending request and drops it after settlement', async () => {
    let resolveFetch!: (response: Response) => void;
    const pendingResponse = new Promise<Response>((resolve) => {
      resolveFetch = resolve;
    });
    const requests = captureFetch(() => pendingResponse);

    const costUsd = 0.05;
    const metadata = { provider: 'pending-provider' };
    const deduction = deductCredits(auth(20), costUsd, metadata);

    try {
      await waitFor(() => requests.length === 1);
      const timeoutMs = 25;
      const startedAt = performance.now();
      const pendingCount = await drainPendingDeductions(timeoutMs);
      const elapsedMs = performance.now() - startedAt;

      expect(pendingCount).toBe(1);
      expect(elapsedMs).toBeGreaterThanOrEqual(timeoutMs - 1);
      expectBillingPost(requests, creditsForCost(costUsd), { provider: 'pending-provider' });
      expect(cacheWrites).toHaveLength(0);
    } finally {
      resolveFetch(Response.json({ credits_remaining: 7.5 }));
      await Promise.allSettled([deduction.recorded]);
    }

    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license.credits).toBe(7.5);
  });
});

// #3086: the licence API applies an `idempotency_key` once and answers a repeat
// with the first reply, so a charge the network dropped is sent once more.
describe('a charge dropped by the network is retried once, under one key (#3086)', () => {
  interface SentCharge {
    atMs: number;
    /** Wall clock, to compare with a cache write's `issuedAtMs`. */
    epochMs: number;
    body: { license_key: string; amount: number; idempotency_key?: string };
  }
  /** What the network does to one send: before the site sees it, after it applied it, or nothing. */
  type Fault = 'reset-before' | 'reset-after' | 'none' | Response;

  function reset(): Error {
    return Object.assign(new Error('The socket connection was closed unexpectedly'), { code: 'ECONNRESET' });
  }

  /** The licence API's contract, with one fault per send (none once `faults` runs out). */
  function fakeSite(faults: Fault[]) {
    const site = { balance: 100, deductions: 0, sent: [] as SentCharge[] };
    const applied = new Map<string, number>();
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const body = JSON.parse(String(init?.body)) as SentCharge['body'];
      site.sent.push({ atMs: performance.now(), epochMs: Date.now(), body });
      const fault = faults[site.sent.length - 1] ?? 'none';
      if (fault instanceof Response) return fault;
      if (fault === 'reset-before') throw reset();
      const key = body.idempotency_key;
      const original = key === undefined ? undefined : applied.get(key);
      if (original !== undefined) {
        return Response.json({ credits_remaining: original }, { headers: { 'Idempotency-Replayed': 'true' } });
      }
      site.balance -= body.amount;
      site.deductions += 1;
      if (key !== undefined) applied.set(key, site.balance);
      if (fault === 'reset-after') throw reset();
      return Response.json({ credits_remaining: site.balance });
    }) as unknown as typeof fetch;
    return site;
  }

  async function charge(requestId: string | undefined = 'req-3086'): Promise<unknown[]> {
    const failures: unknown[] = [];
    await deductCredits(auth(100), 0.05, { endpoint: '/transcribe' }, {
      requestId,
      onFailure: (failure) => failures.push(failure),
    }).recorded;
    return failures;
  }

  const amount = creditsForCost(0.05);

  for (const fault of ['reset-before', 'reset-after'] as const) {
    test(`${fault} then success charges exactly once, with the same key and body`, async () => {
      const warnings = captureWarnings();
      const site = fakeSite([fault]);

      expect(await charge()).toEqual([]);

      expect(site.sent).toHaveLength(2);
      expect(site.sent[1]!.body).toEqual(site.sent[0]!.body);
      expect(site.sent[0]!.body.idempotency_key).toMatch(/^req-3086:[0-9a-f-]{36}$/);
      expect(site.deductions).toBe(1);
      expect(site.balance).toBe(100 - amount);
      expect(cacheWrites.map((write) => write.license.credits)).toEqual([100 - amount]);

      const waitedMs = site.sent[1]!.atMs - site.sent[0]!.atMs;
      expect(waitedMs).toBeGreaterThanOrEqual(245);

      // One line about the first send, and no key in it.
      expect(warnings).toHaveLength(1);
      const line = String(warnings[0]?.[0]);
      expect(JSON.parse(line)).toEqual({
        event: 'credits.charge_retry',
        requestId: 'req-3086',
        endpoint: '/transcribe',
        errorCode: 'ECONNRESET',
        chargeElapsedMs: expect.any(Number),
        region: expect.any(String),
      });
      expect(line).not.toContain('lic_test');
      expect(line).not.toContain(site.sent[0]!.body.idempotency_key!);
    });
  }

  test('a second drop is not retried again, and is reported once', async () => {
    captureWarnings();
    const site = fakeSite(['reset-before', 'reset-before']);

    expect(await charge()).toEqual([expect.objectContaining({ kind: 'network', errorCode: 'ECONNRESET' })]);

    expect(site.sent).toHaveLength(2);
    expect(site.deductions).toBe(0);
    expect(cacheWrites).toHaveLength(0);
  });

  for (const status of [400, 401, 409, 413, 429, 500, 502, 503]) {
    test(`HTTP ${status} is an answer and is never retried`, async () => {
      captureWarnings();
      const site = fakeSite([Response.json({ error: 'refused' }, { status })]);

      expect(await charge()).toEqual([{ kind: 'http', status }]);

      expect(site.sent).toHaveLength(1);
    });
  }

  test('an HTTP error answering the retry is reported and ends it', async () => {
    captureWarnings();
    const site = fakeSite(['reset-before', Response.json({ error: 'refused' }, { status: 503 })]);

    expect(await charge()).toEqual([{ kind: 'http', status: 503 }]);

    expect(site.sent).toHaveLength(2);
  });

  test('a fault after the site answered is not a dropped charge: a bad 2xx body or a failed cache write', async () => {
    captureWarnings();
    const malformed = fakeSite([new Response('{malformed-json', { status: 200 })]);
    expect(await charge()).toEqual([]);
    expect(malformed.sent).toHaveLength(1);

    cacheLicenseImplementation = async () => { throw new Error('redis is down'); };
    const accepted = fakeSite([]);
    await charge();
    expect(accepted.sent).toHaveLength(1);

    const refused = fakeSite([Response.json({ error: 'License is revoked' }, { status: 400 })]);
    await charge();
    expect(refused.sent).toHaveLength(1);
  });

  test('distinct requests send distinct keys, and so do two charges of one request id', async () => {
    const site = fakeSite([]);

    await Promise.all([charge('req-a'), charge('req-b'), charge('req-b')]);

    const keys = site.sent.map((sent) => sent.body.idempotency_key);
    expect(new Set(keys).size).toBe(3);
    expect(site.deductions).toBe(3);
  });

  test('the bare request id is never the key: the client can know it before the charge', async () => {
    const site = fakeSite([]);

    await charge('req-known-to-client');

    expect(site.sent[0]!.body.idempotency_key).not.toBe('req-known-to-client');
  });

  test('a charge with no request id sends no key and is not retried', async () => {
    captureWarnings();
    const site = fakeSite(['reset-after']);
    const failures: unknown[] = [];

    await deductCredits(auth(100), 0.05, {}, { onFailure: (failure) => failures.push(failure) }).recorded;

    expect(site.sent).toHaveLength(1);
    expect(site.sent[0]!.body).not.toHaveProperty('idempotency_key');
    expect(failures).toHaveLength(1);
  });

  // The licence cache keeps the reply asked for LAST. A replayed balance is as
  // old as the first send, so it must not pass for the newer one.
  test('a replayed reply is cached stamped with the first send, a fresh one with the retry', async () => {
    captureWarnings();
    for (const { fault, stampedWith } of [
      { fault: 'reset-after', stampedWith: 'first' },
      { fault: 'reset-before', stampedWith: 'retry' },
    ] as const) {
      cacheWrites.length = 0;
      const site = fakeSite([fault]);
      await charge();

      const issuedAtMs = cacheWrites[0]!.license.issuedAtMs!;
      const [first, retry] = site.sent;
      if (stampedWith === 'first') {
        expect(issuedAtMs).toBeLessThanOrEqual(first!.epochMs);
      } else {
        expect(issuedAtMs).toBeGreaterThan(first!.epochMs);
        expect(issuedAtMs).toBeLessThanOrEqual(retry!.epochMs);
      }
    }
  });

  test('a shutdown drain waits for the retry', async () => {
    captureWarnings();
    const site = fakeSite(['reset-before']);
    const pending = charge();
    await waitFor(() => site.sent.length === 1);

    expect(await drainPendingDeductions(2000)).toBe(1);

    expect(site.deductions).toBe(1);
    await pending;
  });
});

// #3015: a dropped charge's network line says when (ms after the fetch went
// out), how (a short error code) and where (the Fly region) the request died,
// so a stale pooled socket can be told from the far end giving up mid-request.
describe('credits.deduction_failed carries the network failure\'s timing, code and region (#3015)', () => {
  const originalConsoleLog = console.log;
  let restoreRegion: () => void = () => {};

  beforeEach(() => {
    restoreRegion = stubEnv('FLY_REGION', 'lhr');
  });

  afterEach(() => {
    console.log = originalConsoleLog;
    restoreRegion();
  });

  /** A Bun-style fetch error: the code on the error itself. */
  function bunReset(): Error {
    return Object.assign(new Error('The socket connection was closed unexpectedly'), { code: 'ECONNRESET' });
  }

  /** A Node/undici-style fetch error: a bare TypeError, the code on its cause. */
  function undiciTimeout(): Error {
    const cause = Object.assign(new Error('connect ETIMEDOUT 203.0.113.1:443'), { code: 'ETIMEDOUT' });
    return new TypeError('fetch failed', { cause });
  }

  function abortError(name: 'AbortError' | 'TimeoutError'): Error {
    return new DOMException('The operation timed out.', name);
  }

  /** Run one charge whose fetch answers `respond`, returning its parsed `credits.deduction_failed` lines. */
  async function deductionFailedLines(respond: () => Response | Promise<Response>): Promise<{
    lines: Array<Record<string, unknown>>;
    raw: string[];
  }> {
    captureFetch(respond);
    captureWarnings();
    const raw: string[] = [];
    console.log = (...args: unknown[]) => {
      if (typeof args[0] === 'string' && args[0].includes('"credits.deduction_failed"')) raw.push(args[0]);
    };
    await deductCredits(auth(20), 0.05, { provider: 'p', content: 'request text' }, {
      onFailure: logDeductionFailure('req-3015', performance.now(), '/transcribe'),
    }).recorded;
    console.log = originalConsoleLog;
    return { lines: raw.map((line) => JSON.parse(line) as Record<string, unknown>), raw };
  }

  const networkCases: Array<{ label: string; error: () => unknown; errorCode: string }> = [
    { label: 'a Bun ECONNRESET (code on the error)', error: bunReset, errorCode: 'ECONNRESET' },
    { label: 'an undici ETIMEDOUT (code on the cause)', error: undiciTimeout, errorCode: 'ETIMEDOUT' },
    { label: 'an AbortError', error: () => abortError('AbortError'), errorCode: 'AbortError' },
    { label: 'a TimeoutError from AbortSignal.timeout', error: () => abortError('TimeoutError'), errorCode: 'TimeoutError' },
  ];

  for (const { label, error, errorCode } of networkCases) {
    test(`${label} logs chargeElapsedMs, errorCode and region beside the existing fields`, async () => {
      const thrown = error();
      const { lines, raw } = await deductionFailedLines(() => { throw thrown; });

      expect(lines).toHaveLength(1);
      const line = lines[0]!;
      expect(line).toEqual({
        event: 'credits.deduction_failed',
        requestId: 'req-3015',
        elapsedMs: expect.any(Number),
        endpoint: '/transcribe',
        reason: 'network_error',
        error: (thrown as Error).message,
        chargeElapsedMs: expect.any(Number),
        errorCode,
        region: 'lhr',
        creditsUsed: creditsForCost(0.05),
      });
      expect(line.chargeElapsedMs as number).toBeGreaterThanOrEqual(0);
      expect(line.elapsedMs as number).toBeGreaterThanOrEqual(0);
      expect(line).not.toHaveProperty('status');
      for (const secret of ['lic_test', 'request text']) expect(raw[0]).not.toContain(secret);
    });
  }

  test('chargeElapsedMs counts from the fetch going out to the throw', async () => {
    const { lines } = await deductionFailedLines(async () => {
      await new Promise<void>((resolve) => setTimeout(resolve, 40));
      throw bunReset();
    });

    expect(lines).toHaveLength(1);
    expect(lines[0]!.chargeElapsedMs as number).toBeGreaterThanOrEqual(35);
  });

  test('off Fly the region is local, as on every other cloud log line', async () => {
    restoreRegion();
    restoreRegion = stubEnv('FLY_REGION', undefined);
    const { lines } = await deductionFailedLines(() => { throw bunReset(); });

    expect(lines[0]).toMatchObject({ reason: 'network_error', errorCode: 'ECONNRESET', region: 'local' });
  });

  test('an http failure line is unchanged: no timing, code or region', async () => {
    const { lines } = await deductionFailedLines(() => Response.json({ error: 'boom' }, { status: 503 }));

    expect(lines).toEqual([{
      event: 'credits.deduction_failed',
      requestId: 'req-3015',
      elapsedMs: expect.any(Number),
      endpoint: '/transcribe',
      reason: 'http_error',
      status: 503,
      creditsUsed: creditsForCost(0.05),
    }]);
  });
});

describe('networkErrorCode', () => {
  test('prefers a code on the error, then on its cause chain, then the error name', () => {
    const withCode = Object.assign(new Error('x'), { code: 'ECONNRESET' });
    expect(networkErrorCode(withCode)).toBe('ECONNRESET');
    expect(networkErrorCode(new TypeError('fetch failed', { cause: withCode }))).toBe('ECONNRESET');
    const deep = new Error('a', { cause: new Error('b', { cause: Object.assign(new Error('c'), { code: 'UND_ERR_SOCKET' }) }) });
    expect(networkErrorCode(deep)).toBe('UND_ERR_SOCKET');
    expect(networkErrorCode(new TypeError('fetch failed'))).toBe('TypeError');
  });

  test('a thrown non-Error, or a code that is not a short token, falls back', () => {
    expect(networkErrorCode('boom')).toBe('unknown');
    expect(networkErrorCode(undefined)).toBe('unknown');
    expect(networkErrorCode({ code: 42 })).toBe('unknown');
    expect(networkErrorCode(Object.assign(new Error('x'), { code: 'has spaces and a key lic_x' }))).toBe('Error');
  });

  test('a cause loop stops at the depth cap', () => {
    const a = new Error('a');
    const b = new Error('b', { cause: a });
    (a as Error & { cause?: unknown }).cause = b;
    expect(networkErrorCode(a)).toBe('Error');
  });
});
