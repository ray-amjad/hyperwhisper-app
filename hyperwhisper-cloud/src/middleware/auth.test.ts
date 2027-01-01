import { afterEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { saveEnv } from '../test-support/env';
import { neverFetch } from '../test-support/fetch-stubs';

const originalFetch = globalThis.fetch;
const restoreLicenseApiUrl = saveEnv('NEXTJS_LICENSE_API_URL');
const restoreInternalSecret = saveEnv('HYPERWHISPER_INTERNAL_SECRET');

type CachedLicense = { isValid: boolean; credits: number; cachedAt: string; creditPoolId?: string; expiresAtMs?: number; issuedAtMs?: number };

const cacheWrites: Array<{ licenseKey: string; license: CachedLicense }> = [];
let cachedLicenseValue: CachedLicense | null = null;

mock.module('../lib/redis', () => ({
  redis: { get: () => { throw new Error('redis client should not be constructed in this test'); } },
  isIPBlocked: async () => false,
  getCachedLicense: async (_licenseKey: string) => cachedLicenseValue,
  cacheLicense: async (licenseKey: string, license: CachedLicense) => {
    cacheWrites.push({ licenseKey, license });
    cachedLicenseValue = license;
  },
}));

const { authDiagnosticsForLog, validateAuth } = await import('./auth');

afterEach(() => {
  cacheWrites.length = 0;
  cachedLicenseValue = null;
  globalThis.fetch = originalFetch;
  restoreLicenseApiUrl();
  restoreInternalSecret();
});

describe('validateAuth', () => {
  test.each([['test-internal-secret', 'test-internal-secret'], [undefined, null]])(
    'sends the internal secret with the lookup when it is set (%s)',
    async (secret, sent) => {
      if (secret === undefined) delete process.env.HYPERWHISPER_INTERNAL_SECRET;
      else process.env.HYPERWHISPER_INTERNAL_SECRET = secret;
      let headers = new Headers();
      globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
        headers = new Headers(init?.headers);
        return Response.json({ valid: true, credits: 5 });
      }) as unknown as typeof fetch;

      expect((await validateAuth({ licenseKey: 'HW-HEADER-FIXTURE' })).ok).toBe(true);
      expect(headers.get('x-internal-secret')).toBe(sent);
    },
  );

  test('rejects a request with no license key, without calling the API', async () => {
    globalThis.fetch = neverFetch('validateAuth should not have called fetch here');

    const result = await validateAuth({});

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(401);
      expect(result.diagnostics).toMatchObject({
        source: 'missing',
        outcome: 'missing_key',
        cacheHit: false,
      });
    }
  });

  test('serves a valid cached license without calling the API', async () => {
    cachedLicenseValue = { isValid: true, credits: 25, cachedAt: 'x' };
    globalThis.fetch = neverFetch('validateAuth should not have called fetch here');

    const result = await validateAuth({ licenseKey: 'abc123' });

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.value.credits).toBe(25);
      expect(result.value.licenseKey).toBe('abc123');
      expect(result.value.identifier).toBe('abc123');
      expect(result.diagnostics).toMatchObject({
        source: 'cache',
        outcome: 'accepted',
        cacheHit: true,
      });
    }
  });

  test('rejects a request with a cached invalid license, without calling the API', async () => {
    cachedLicenseValue = { isValid: false, credits: 0, cachedAt: 'x' };
    globalThis.fetch = neverFetch('validateAuth should not have called fetch here');

    const result = await validateAuth({ licenseKey: 'bad-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(401);
      expect(result.diagnostics).toMatchObject({
        source: 'cache',
        outcome: 'cached_invalid',
        cacheHit: true,
      });
    }
  });

  test('forceRefresh bypasses a valid cache entry and re-validates via the API', async () => {
    cachedLicenseValue = { isValid: true, credits: 25, cachedAt: 'x' };
    globalThis.fetch = mock(async () => Response.json({ valid: true, credits: 99 })) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'abc123' }, true);

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.value.credits).toBe(99);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'accepted',
        upstreamStatus: 200,
      });
    }
    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 99 });
  });

  test('validates via the API on a cache miss and caches a valid verdict', async () => {
    globalThis.fetch = mock(async () => Response.json({ valid: true, credits: 7 })) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'fresh-key' });

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.value.credits).toBe(7);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'accepted',
        cacheHit: false,
        upstreamStatus: 200,
      });
    }
    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 7 });
  });

  test('carries and caches the credit_pool_id the API reports (#2026)', async () => {
    const pool = 'c'.repeat(64);
    globalThis.fetch = mock(async () => Response.json({ valid: true, credits: 7, credit_pool_id: pool })) as unknown as typeof fetch;

    const fresh = await validateAuth({ licenseKey: 'pooled-key' });

    expect(fresh.ok && fresh.value.creditPoolId).toBe(pool);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 7, creditPoolId: pool });

    // The next request reads it back from the cache.
    globalThis.fetch = neverFetch('validateAuth should not have called fetch here');
    const cached = await validateAuth({ licenseKey: 'pooled-key' });
    expect(cached.ok && cached.value.creditPoolId).toBe(pool);
  });

  test('drops a missing or malformed credit_pool_id, so holds stay per key (#2026)', async () => {
    for (const creditPoolId of [undefined, '', 'short', 42, 'has spaces in it but is long enough', 'x'.repeat(129)]) {
      cacheWrites.length = 0;
      globalThis.fetch = mock(async () => Response.json({ valid: true, credits: 7, credit_pool_id: creditPoolId })) as unknown as typeof fetch;

      const result = await validateAuth({ licenseKey: 'plain-key' }, true);

      expect(result.ok).toBe(true);
      if (result.ok) expect(result.value).not.toHaveProperty('creditPoolId');
      expect(cacheWrites[0]?.license).not.toHaveProperty('creditPoolId');
    }
  });

  test('caches the end of a temporary key, and nothing when there is none or it is not a time', async () => {
    const end = '2026-12-28T15:00:00.000Z';
    for (const [expires_at, expiresAtMs] of [[end, Date.parse(end)], [undefined, undefined], ['soon', undefined], [42, undefined]]) {
      cacheWrites.length = 0;
      globalThis.fetch = mock(async () => Response.json({ valid: true, credits: 7, expires_at })) as unknown as typeof fetch;

      await validateAuth({ licenseKey: 'temporary-key' }, true);

      expect(cacheWrites[0]?.license.expiresAtMs).toBe(expiresAtMs as number | undefined);
    }
  });

  test('never caches a credit_pool_id for a refused key', async () => {
    globalThis.fetch = mock(async () => Response.json({ valid: false, credit_pool_id: 'd'.repeat(64) }, { status: 400 })) as unknown as typeof fetch;

    await validateAuth({ licenseKey: 'refused-key' });

    expect(cacheWrites[0]?.license).toEqual({ isValid: false, credits: 0, cachedAt: expect.any(String), issuedAtMs: expect.any(Number) });
  });

  test('stamps the cache write with the time taken BEFORE the validate request went out (#2026)', async () => {
    const pool = 'b'.repeat(64);
    const clock = spyOn(Date, 'now').mockReturnValue(1_000);
    try {
      globalThis.fetch = mock(async () => {
        // The reply arrives later: a stamp taken after the fetch reads 9000.
        clock.mockReturnValue(9_000);
        return Response.json({ valid: true, credits: 7, credit_pool_id: pool });
      }) as unknown as typeof fetch;

      await validateAuth({ licenseKey: 'stamped-key' }, true);

      expect(cacheWrites[0]?.license).toMatchObject({ credits: 7, creditPoolId: pool, issuedAtMs: 1_000 });
    } finally {
      clock.mockRestore();
    }
  });

  test('sends only the license validation contract to the configured API with a timeout signal', async () => {
    process.env.NEXTJS_LICENSE_API_URL = 'https://licenses.example.test///';
    let receivedUrl = '';
    let receivedInit: RequestInit | undefined;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      receivedUrl = String(input);
      receivedInit = init;
      return Response.json({ valid: true, credits: 12 });
    }) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'boundary-key' });

    expect(result.ok).toBe(true);
    expect(receivedUrl).toBe('https://licenses.example.test/api/license/validate');
    expect(receivedInit?.method).toBe('POST');
    expect(receivedInit?.headers).toEqual({ 'Content-Type': 'application/json' });
    expect(JSON.parse(String(receivedInit?.body))).toEqual({
      license_key: 'boundary-key',
      include_credits: true,
    });
    expect(receivedInit?.signal).toBeInstanceOf(AbortSignal);
    expect(receivedInit?.signal?.aborted).toBe(false);
  });

  test('caches the definitive 400 invalid verdict from the API', async () => {
    globalThis.fetch = mock(async () =>
      Response.json({ valid: false, error: 'invalid request' }, { status: 400 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'revoked-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(401);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_invalid',
        upstreamStatus: 400,
      });
    }
    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license.isValid).toBe(false);
  });

  for (const upstreamStatus of [401, 403, 404]) {
    test(`never accepts or caches a valid-looking payload from a ${upstreamStatus} response`, async () => {
      const apiFetch = mock(async () =>
        Response.json({ valid: true, credits: 1_000_000 }, { status: upstreamStatus })
      );
      globalThis.fetch = apiFetch as unknown as typeof fetch;
      const licenseKey = `status-${upstreamStatus}-fixture`;

      const firstResult = await validateAuth({ licenseKey });

      expect(firstResult.ok).toBe(false);
      if (!firstResult.ok) {
        expect(firstResult.response.status).toBe(503);
        expect(firstResult.diagnostics).toMatchObject({
          source: 'api',
          outcome: 'api_status_body_mismatch',
          cacheHit: false,
          upstreamStatus,
        });
      }
      expect(cacheWrites).toHaveLength(0);

      const secondResult = await validateAuth({ licenseKey });

      expect(secondResult.ok).toBe(false);
      if (!secondResult.ok) {
        expect(secondResult.response.status).toBe(503);
        expect(secondResult.diagnostics).toMatchObject({
          source: 'api',
          outcome: 'api_status_body_mismatch',
          cacheHit: false,
          upstreamStatus,
        });
      }
      expect(apiFetch).toHaveBeenCalledTimes(2);
      expect(cacheWrites).toHaveLength(0);
    });
  }

  test('does not cache an unexpected non-success status with an invalid body', async () => {
    const apiFetch = mock(async () =>
      Response.json({ valid: false }, { status: 418 })
    );
    globalThis.fetch = apiFetch as unknown as typeof fetch;

    const firstResult = await validateAuth({ licenseKey: 'unexpected-status-key' });
    const secondResult = await validateAuth({ licenseKey: 'unexpected-status-key' });

    expect(firstResult.ok).toBe(false);
    expect(secondResult.ok).toBe(false);
    if (!firstResult.ok) {
      expect(firstResult.response.status).toBe(503);
      expect(firstResult.diagnostics).toMatchObject({
        outcome: 'api_unexpected_status',
        upstreamStatus: 418,
      });
    }
    expect(apiFetch).toHaveBeenCalledTimes(2);
    expect(cacheWrites).toHaveLength(0);
  });

  test('answers 503 to a 400 it cannot read, and caches nothing', async () => {
    globalThis.fetch = mock(async () =>
      new Response('<html>not JSON</html>', { status: 400 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'malformed-request-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_invalid_json',
        upstreamStatus: 400,
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('fails closed on a transient 5xx without caching, so a retry hits the API again', async () => {
    globalThis.fetch = mock(async () => new Response('upstream down', { status: 503 })) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'transient-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_transient_status',
        upstreamStatus: 503,
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('answers a busy site with a retryable 503, not an invalid-key 401, and caches nothing', async () => {
    globalThis.fetch = mock(async () =>
      Response.json({ valid: false }, { status: 429 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'rate-limited-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(Number(result.response.headers.get('Retry-After'))).toBeGreaterThanOrEqual(1);
      const body = await result.response.json() as Record<string, unknown>;
      expect(body.error).toBe('License check unavailable');
      // macOS reads the balance route's error body as a map of strings.
      expect(Object.values(body).every((value) => typeof value === 'string')).toBe(true);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_transient_status',
        upstreamStatus: 429,
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('never accepts a valid-looking payload carried by a transient error response', async () => {
    globalThis.fetch = mock(async () =>
      Response.json({ valid: true, credits: 1_000_000 }, { status: 503 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'error-payload-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.diagnostics.outcome).toBe('api_status_body_mismatch');
      expect(result.diagnostics.upstreamStatus).toBe(503);
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('classifies a malformed transient response by its status and leaves the cache untouched', async () => {
    globalThis.fetch = mock(async () =>
      new Response('<html>temporary failure</html>', { status: 502 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'bad-gateway-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.diagnostics).toMatchObject({
        outcome: 'api_transient_status',
        upstreamStatus: 502,
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('fails closed on a network error without caching the result', async () => {
    globalThis.fetch = mock(async () => {
      throw new TypeError('fetch failed', { cause: { code: 'ECONNREFUSED' } });
    }) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'unreachable-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_network_error',
        apiErrorCode: 'ECONNREFUSED',
        apiErrorType: 'type_error',
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('treats a timeout the same as any other network failure: fails closed, does not cache', async () => {
    globalThis.fetch = mock(async () => {
      const error = new DOMException('The operation timed out.', 'TimeoutError');
      throw error;
    }) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'slow-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_timeout',
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('answers 503 to a 2xx reply it cannot read, and caches nothing', async () => {
    globalThis.fetch = mock(async () => new Response('not json', { status: 200 })) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'malformed-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.response.status).toBe(503);
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_invalid_json',
        upstreamStatus: 200,
      });
    }
    expect(cacheWrites).toHaveLength(0);
  });

  test('classifies valid JSON with the wrong shape as invalid JSON', async () => {
    globalThis.fetch = mock(async () => Response.json('not an object')) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'wrong-shape-key' });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.diagnostics).toMatchObject({
        source: 'api',
        outcome: 'api_invalid_json',
        upstreamStatus: 200,
      });
    }
  });

  // #2059: the check itself failed, so nobody knows whether the key is good.
  test.each<[string, () => Response]>([
    ['a site database fault', () => Response.json({ valid: false, error: 'Failed to validate license. Please try again later.', reason: 'lookup_failed' }, { status: 500 })],
    ['a proxy 403 page', () => new Response('<html>blocked</html>', { status: 403 })],
    ['a missing route', () => new Response('Not found', { status: 404 })],
    ['a 200 with no verdict in it', () => Response.json({})],
    ['a 400 with no verdict in it', () => Response.json({ error: 'bad gateway' }, { status: 400 })],
    ['a 400 that claims the key is valid', () => Response.json({ valid: true, credits: 9 }, { status: 400 })],
  ])('%s is a retryable 503 that does not call the key invalid', async (_name, reply) => {
    globalThis.fetch = mock(async () => reply()) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'paying-key' });

    if (result.ok) throw new Error('an unchecked key was let through');
    expect(result.response.status).toBe(503);
    expect(result.response.headers.get('Retry-After')).toBe('10');
    const body = await result.response.json() as Record<string, unknown>;
    expect(body.code).toBe('license_check_unavailable');
    expect(JSON.stringify(body)).not.toMatch(/invalid|expired/i);
    expect(cacheWrites).toHaveLength(0);
  });

  test('a real refusal stays a 401', async () => {
    globalThis.fetch = mock(async () =>
      Response.json({ valid: false, error: 'License is revoked', reason: 'not_entitled' }, { status: 400 })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'revoked-key' });

    expect(!result.ok && result.response.status).toBe(401);
    expect(cacheWrites[0]?.license.isValid).toBe(false);
  });

  test('defaults malformed credits to zero so an accepted license cannot gain a synthetic balance', async () => {
    globalThis.fetch = mock(async () =>
      Response.json({ valid: true, credits: 'unlimited' })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'bad-credits-key' });

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.value.credits).toBe(0);
    }
    expect(cacheWrites).toHaveLength(1);
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 0 });
  });

  test('defaults non-finite credits to zero at the shared validation boundary', async () => {
    globalThis.fetch = mock(async () =>
      new Response('{"valid":true,"credits":1e400}', {
        headers: { 'Content-Type': 'application/json' },
      })
    ) as unknown as typeof fetch;

    const result = await validateAuth({ licenseKey: 'non-finite-credits-key' });

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.value.credits).toBe(0);
    }
    expect(cacheWrites[0]?.license).toMatchObject({ isValid: true, credits: 0 });
  });
});

describe('authDiagnosticsForLog', () => {
  test('maps diagnostics to stable log fields without adding credential data', () => {
    const logged = authDiagnosticsForLog({
      source: 'api',
      outcome: 'api_network_error',
      cacheHit: false,
      elapsedMs: 14,
      apiElapsedMs: 12,
      apiErrorCode: 'ECONNRESET',
      apiErrorType: 'type_error',
    });

    expect(logged).toEqual({
      authSource: 'api',
      authOutcome: 'api_network_error',
      authCacheHit: false,
      authElapsedMs: 14,
      authApiElapsedMs: 12,
      authApiErrorCode: 'ECONNRESET',
      authApiErrorType: 'type_error',
      authUpstreamStatus: undefined,
    });
    expect(Object.keys(logged).some((key) => /key|licen[cs]e/i.test(key))).toBe(false);
  });
});
