// The credit-hold lifecycle (#2008) below the routes: the request scope, the
// settle hand-off in `deductCredits`, and the overspend write-off. The store is
// the in-memory twin of the Lua script; `../lib/redis` is mocked only because
// `credits.ts` writes the balance cache through it.

import { afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { stubEnv } from '../test-support/env';
import { MAX_AUDIO_SIZE_BYTES } from '../lib/constants';
import { computeUploadTimeoutMs } from '../providers/utils';
import type { AuthContext } from './auth';
import type { CreditHoldStore, ReserveHoldRequest, ReserveHoldResult } from '../lib/credit-hold-store';
import { createMemoryCreditHoldStore, type MemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import { RedisNotConfiguredError } from '../lib/redis-client';

const cacheWrites: number[] = [];
mock.module('../lib/redis', () => ({
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => null,
  cacheLicense: async (_key: string, license: { credits: number }) => { cacheWrites.push(license.credits); },
}));

const { deductCredits, drainPendingDeductions, validateCredits } = await import('./credits');
const {
  CreditHold,
  REQUEST_HOLD_TTL_MS,
  drainPendingHoldReleases,
  requestHoldFor,
  reserveSessionHold,
  setCreditHoldStoreForTests,
  withCreditHoldScope,
} = await import('./credit-holds');

const ACCOUNT = 'acct-holds';
const originalFetch = globalThis.fetch;

let store: MemoryCreditHoldStore;
let events: string[];
let shortfalls: Array<Record<string, unknown>>;
const originalWarn = console.warn;

function auth(credits: number): AuthContext {
  return { identifier: ACCOUNT, licenseKey: ACCOUNT, credits };
}

async function captureErrors(run: () => Promise<void>): Promise<string[]> {
  const lines: string[] = [];
  const originalError = console.error;
  console.error = (...args: unknown[]) => { lines.push(args.map(String).join(' ')); };
  try {
    await run();
  } finally {
    console.error = originalError;
  }
  return lines;
}

async function settle(): Promise<void> {
  await drainPendingDeductions(2000);
  await drainPendingHoldReleases(2000);
}

beforeEach(() => {
  store = createMemoryCreditHoldStore();
  setCreditHoldStoreForTests(store);
  events = [];
  shortfalls = [];
  cacheWrites.length = 0;
  console.warn = (...args: unknown[]) => {
    const first = args[0];
    if (typeof first === 'string' && first.includes('credits_shortfall')) {
      shortfalls.push(JSON.parse(first) as Record<string, unknown>);
      return;
    }
    originalWarn(...args);
  };
  globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
    const amount = (JSON.parse(String(init?.body)) as { amount: number }).amount;
    events.push(`charge:${amount}`);
    return Response.json({ credits_remaining: 0 });
  }) as unknown as typeof fetch;
});

afterEach(async () => {
  await settle();
  console.warn = originalWarn;
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
});

describe('withCreditHoldScope', () => {
  test('releases the hold when the handler throws', async () => {
    await expect(withCreditHoldScope(async () => {
      expect((await validateCredits(auth(10), 4)).ok).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(4000);
      throw new Error('handler blew up');
    })).rejects.toThrow('handler blew up');
    await settle();
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('releases the hold of a request that billed nothing', async () => {
    await withCreditHoldScope(async () => {
      await validateCredits(auth(10), 4);
    });
    await settle();
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a second check in one request resizes its hold instead of taking another', async () => {
    await withCreditHoldScope(async () => {
      const a = auth(10);
      await validateCredits(a, 2);
      await validateCredits(a, 5);
      expect(store.holds(ACCOUNT).size).toBe(1);
      expect(store.outstandingMilli(ACCOUNT)).toBe(5000);
    });
  });

  test('a floor check (`hold: false`) takes no hold', async () => {
    await withCreditHoldScope(async () => {
      expect((await validateCredits(auth(10), 2, { hold: false })).ok).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    });
  });

  test('outside a scope, validateCredits fails open, holds nothing, and logs credits_hold.no_scope once (#2043)', async () => {
    const lines = await captureErrors(async () => {
      expect((await validateCredits(auth(10), 4)).ok).toBe(true);
    });
    expect(store.calls).toEqual([]);
    const noScope = lines.filter((line) => line.includes('credits_hold.no_scope'));
    expect(noScope).toHaveLength(1);
    expect(JSON.parse(noScope[0]!)).toEqual({ event: 'credits_hold.no_scope', failOpen: true, estimatedCredits: 4 });
    expect(noScope[0]).not.toContain(ACCOUNT);
  });

  test('outside a scope, `hold: false` logs nothing', async () => {
    const lines = await captureErrors(async () => {
      expect((await validateCredits(auth(10), 4, { hold: false })).ok).toBe(true);
    });
    expect(store.calls).toEqual([]);
    expect(lines).toEqual([]);
  });

  test('inside a scope, a holding call logs no credits_hold.no_scope', async () => {
    const lines = await captureErrors(async () => {
      await withCreditHoldScope(async () => {
        expect((await validateCredits(auth(10), 4)).ok).toBe(true);
      });
    });
    expect(lines.filter((line) => line.includes('credits_hold.no_scope'))).toEqual([]);
  });

  test('two keys on one credit pool hold against one balance, and release from the pool (#2026)', async () => {
    const pool = 'b'.repeat(64);
    const keyA: AuthContext = { identifier: 'key-a', licenseKey: 'key-a', credits: 10, creditPoolId: pool };
    const keyB: AuthContext = { identifier: 'key-b', licenseKey: 'key-b', credits: 10, creditPoolId: pool };
    await withCreditHoldScope(async () => {
      expect((await validateCredits(keyA, 6)).ok).toBe(true);
      await withCreditHoldScope(async () => {
        const refused = await validateCredits(keyB, 6);
        expect(refused.ok).toBe(false);
      });
      expect(store.outstandingMilli(`pool:${pool}`)).toBe(6000);
      expect(store.outstandingMilli('key-a')).toBe(0);
    });
    await settle();
    expect(store.outstandingMilli(`pool:${pool}`)).toBe(0);
    expect(store.calls.filter((call) => call.op === 'release').map((call) => call.account)).toEqual([`pool:${pool}`]);
  });
});

describe('long HTTP requests', () => {
  test('eight of ten credits stay reserved past minute 15 and the largest upload budget', async () => {
    const clock = spyOn(Date, 'now');
    const start = Date.now();
    const budget = computeUploadTimeoutMs(MAX_AUDIO_SIZE_BYTES);
    try {
      expect(REQUEST_HOLD_TTL_MS).toBeGreaterThanOrEqual(budget);
      await withCreditHoldScope(async () => {
        const first = auth(10);
        expect((await validateCredits(first, 8)).ok).toBe(true);
        for (const elapsed of [16 * 60_000, budget]) {
          clock.mockReturnValue(start + elapsed);
          const second = await withCreditHoldScope(() => validateCredits(auth(10), 8));
          expect(!second.ok && second.response.status).toBe(402);
        }
        expect(await requestHoldFor(first)!.cover(8)).toBe(8);
      });
    } finally {
      clock.mockRestore();
    }
  });

  test('renewal keeps a provisional hold provisional and extends a firm one', async () => {
    const timer = spyOn(globalThis, 'setTimeout');
    const start = Date.now();
    const clock = spyOn(Date, 'now').mockReturnValue(start);
    try {
      await withCreditHoldScope(async () => {
        const first = auth(10);
        await validateCredits(first, 1, { provisional: true });
        const hold = requestHoldFor(first)!;
        const fire = async () => {
          const [callback, delay] = timer.mock.calls.at(-1)!;
          expect(Number(delay)).toBeLessThan(REQUEST_HOLD_TTL_MS);
          (callback as () => void)();
          await Bun.sleep(0);
        };
        await fire();
        expect([...store.holds(ACCOUNT).keys()]).toEqual([`p:${hold.id}`]);
        await validateCredits(first, 8);
        clock.mockReturnValue(start + REQUEST_HOLD_TTL_MS / 3);
        await fire();
        clock.mockReturnValue(start + REQUEST_HOLD_TTL_MS + 1);
        const second = await withCreditHoldScope(() => validateCredits(auth(10), 8));
        expect(second.ok).toBe(false);
        expect(store.outstandingMilli(ACCOUNT)).toBe(8000);
      });
    } finally {
      timer.mockRestore();
      clock.mockRestore();
    }
    await settle();
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a missed renewal cannot settle from an expired local amount', async () => {
    const start = Date.now();
    const clock = spyOn(Date, 'now').mockReturnValue(start);
    try {
      await withCreditHoldScope(async () => {
        const first = auth(10);
        await validateCredits(first, 8);
        clock.mockReturnValue(start + REQUEST_HOLD_TTL_MS + 1);
        await withCreditHoldScope(async () => {
          expect((await validateCredits(auth(10), 8)).ok).toBe(true);
          expect(await requestHoldFor(first)!.cover(8)).toBe(2);
          expect(store.outstandingMilli(ACCOUNT)).toBe(10_000);
        });
      });
    } finally {
      clock.mockRestore();
    }
  });
});

describe('settling a hold through deductCredits', () => {
  test('releases the hold only after the licence API answered and the cache was rewritten', async () => {
    const order: string[] = [];
    const tracking: CreditHoldStore = {
      reserve: (request) => store.reserve(request),
      release: async (account, holdId) => {
        order.push(`release(cache=${cacheWrites.length})`);
        await store.release(account, holdId);
      },
    };
    setCreditHoldStoreForTests(tracking);
    globalThis.fetch = mock(async () => {
      order.push('charge');
      return Response.json({ credits_remaining: 7 });
    }) as unknown as typeof fetch;

    await withCreditHoldScope(async () => {
      const a = auth(10);
      await validateCredits(a, 3);
      void deductCredits(a, 0.003, { endpoint: '/transcribe' });
    });
    await settle();

    expect(order).toEqual(['charge', 'release(cache=1)']);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a network retry keeps the original hold until the site answers', async () => {
    const restore = stubEnv('HYPERWHISPER_INTERNAL_SECRET', crypto.randomUUID());
    const held: number[] = [];
    globalThis.fetch = mock(async () => {
      held.push(store.outstandingMilli(ACCOUNT));
      if (held.length === 1) throw Object.assign(new Error('reset'), { code: 'ECONNRESET' });
      return Response.json({ credits_remaining: 2 });
    }) as unknown as typeof fetch;
    try {
      await withCreditHoldScope(async () => {
        const first = { ...auth(10), settlementRef: `${crypto.randomUUID()}.${'a'.repeat(64)}` };
        await validateCredits(first, 8);
        void deductCredits(first, 0, {}, { exactCredits: 8, requestId: crypto.randomUUID() });
      });
      await settle();
      expect(held).toEqual([8000, 8000]);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    } finally {
      restore();
    }
  });

  test('a stalled grow reports the uncapped credits after the 2 s deadline, and the charge still settles', async () => {
    // The first reserve (validateCredits) answers; the grow that deductCredits
    // asks for above the hold stalls until the test lets it go.
    let unstall!: () => void;
    const stalled = new Promise<void>((resolve) => { unstall = resolve; });
    let reserves = 0;
    const inner = store;
    setCreditHoldStoreForTests({
      reserve: async (request: ReserveHoldRequest): Promise<ReserveHoldResult> => {
        reserves += 1;
        if (reserves > 1) await stalled;
        return inner.reserve(request);
      },
      release: (account: string, holdId: string) => inner.release(account, holdId),
    } satisfies CreditHoldStore);
    const deadlineLines: string[] = [];
    const warn = console.warn;
    console.warn = (...args: unknown[]) => {
      if (typeof args[0] === 'string' && args[0].includes('credits.settle_report_deadline')) {
        deadlineLines.push(args[0]);
        return;
      }
      warn(...args);
    };
    try {
      await withCreditHoldScope(async () => {
        const a = auth(10);
        await validateCredits(a, 1);
        const started = performance.now();
        // 2.5 credits, above the 1-credit hold, so the report waits on the grow.
        const deduction = deductCredits(a, 0.0025, { endpoint: '/transcribe' });
        expect(await deduction.credits).toBe(2.5);
        expect(performance.now() - started).toBeGreaterThanOrEqual(1900);
        expect(deadlineLines).toHaveLength(1);
        expect(events).toEqual([]);
        unstall();
        expect(await deduction.recorded).toBe(2.5);
      });
    } finally {
      unstall();
      console.warn = warn;
    }
    await settle();
    expect(events).toEqual(['charge:2.5']);
  }, 10_000);

  test('a charge above the hold is grown into the free balance and charged in full', async () => {
    await withCreditHoldScope(async () => {
      const a = auth(10);
      await validateCredits(a, 1);
      // 2.5 credits.
      expect(await deductCredits(a, 0.0025, { endpoint: '/transcribe' }).recorded).toBe(2.5);
    });
    await settle();
    expect(events).toEqual(['charge:2.5']);
    expect(shortfalls).toEqual([]);
  });

  test('the part another request holds is written off and logged as credits_shortfall', async () => {
    await store.reserve({
      account: ACCOUNT, holdId: 'other', minMilli: 8000, maxMilli: 8000,
      balanceMilli: 10_000, nowMs: Date.now(), ttlMs: 60_000,
    });
    await withCreditHoldScope(async () => {
      const a = auth(10);
      await validateCredits(a, 1);
      // 3 credits used against 1 held and 1 more free: 2 charged, 1 written off.
      expect(await deductCredits(a, 0.003, { endpoint: '/transcribe' }).recorded).toBe(2);
    });
    await settle();

    expect(events).toEqual(['charge:2']);
    expect(shortfalls).toEqual([{
      event: 'credits_shortfall',
      source: 'cloud',
      reason: 'settle_above_hold',
      endpoint: '/transcribe',
      creditsUsed: 3,
      creditsCharged: 2,
      heldCredits: 2,
      shortfallCredits: 1,
    }]);
    expect(JSON.stringify(shortfalls)).not.toContain(ACCOUNT);
    expect([...store.holds(ACCOUNT).keys()]).toEqual(['other']);
  });

  test('a refused licence write still releases the hold', async () => {
    globalThis.fetch = mock(async () => Response.json({ error: 'nope' }, { status: 500 })) as unknown as typeof fetch;
    await withCreditHoldScope(async () => {
      const a = auth(10);
      await validateCredits(a, 1);
      void deductCredits(a, 0.001, { endpoint: '/transcribe' });
    });
    await settle();
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });
});

describe('a reservation whose reply was lost (#2921)', () => {
  // The script ran in Redis, then the reply never came back (network error or
  // timeout after the EVAL). `lossyStore` throws after the memory twin has
  // already applied the write, which is exactly that.
  function lossyStore(loseReply: (call: number) => boolean): CreditHoldStore {
    let call = 0;
    return {
      async reserve(request) {
        const result = await store.reserve(request);
        call += 1;
        if (loseReply(call)) throw new Error('fetch failed: socket closed before response');
        return result;
      },
      release: (account, holdId) => store.release(account, holdId),
    };
  }

  test('a hold whose reserve reply was lost is still released when the request ends', async () => {
    setCreditHoldStoreForTests(lossyStore((call) => call === 1));
    await captureErrors(async () => {
      // Request 1: 5-credit estimate, reply lost -> fails open, is served,
      // bills nothing (e.g. the provider failed) and ends.
      const first = await withCreditHoldScope(() => validateCredits(auth(5), 5));
      expect(first.ok).toBe(true);
      await settle();

      // Request 2 on the same key a moment later, same 5-credit balance.
      const second = await withCreditHoldScope(() => validateCredits(auth(5), 5));
      await settle();

      expect(second.ok).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    });
  });

  test('a lost reply on a RESIZE of a granted hold is released whole when the request ends', async () => {
    setCreditHoldStoreForTests(lossyStore((call) => call === 2));
    await captureErrors(async () => {
      await withCreditHoldScope(async () => {
        const a = auth(10);
        expect((await validateCredits(a, 2)).ok).toBe(true);
        // The resize to 5 lands in Redis but its reply is lost: the hold
        // believes it has 2, Redis has 5.
        expect((await validateCredits(a, 5)).ok).toBe(true);
        expect(store.outstandingMilli(ACCOUNT)).toBe(5000);
      });
    });
    await settle();
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    expect(store.calls.filter((call) => call.op === 'release')).toHaveLength(1);
  });

  test('a lost reply on the settle-time grow fails open, charges in full, and releases after the charge', async () => {
    const order: string[] = [];
    const lossy = lossyStore((call) => call === 2);
    setCreditHoldStoreForTests({
      reserve: lossy.reserve,
      release: async (account, holdId) => {
        order.push(`release(cache=${cacheWrites.length})`);
        await store.release(account, holdId);
      },
    });
    globalThis.fetch = mock(async () => {
      order.push('charge');
      return Response.json({ credits_remaining: 7 });
    }) as unknown as typeof fetch;

    await captureErrors(async () => {
      await withCreditHoldScope(async () => {
        const a = auth(10);
        await validateCredits(a, 1);
        // 2.5 credits, above the 1-credit hold: the grow lands, its reply is lost.
        expect(await deductCredits(a, 0.0025, { endpoint: '/transcribe' }).recorded).toBe(2.5);
      });
      await settle();
    });

    expect(order).toEqual(['charge', 'release(cache=1)']);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a lost reply on a live session hold is released by the session', async () => {
    setCreditHoldStoreForTests(lossyStore(() => true));
    await captureErrors(async () => {
      const { hold, outcome } = await reserveSessionHold(auth(10), 1, 5);
      expect(outcome.kind).toBe('unavailable');
      expect(store.outstandingMilli(ACCOUNT)).toBe(5000);
      await hold.release();
    });
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a refusal with a known reply wrote nothing and calls no release', async () => {
    // Another request holds 8 of the 10 credits, so the store refuses 5.
    await store.reserve({
      account: ACCOUNT, holdId: 'other', minMilli: 8000, maxMilli: 8000,
      balanceMilli: 10_000, nowMs: Date.now(), ttlMs: 60_000,
    });
    await withCreditHoldScope(async () => {
      expect((await validateCredits(auth(10), 5)).ok).toBe(false);
    });
    await settle();
    expect(store.calls.map((call) => call.op)).toEqual(['reserve', 'reserve']);
    expect([...store.holds(ACCOUNT).keys()]).toEqual(['other']);
  });

  test('an unconfigured store never sent the script and calls no release', async () => {
    let releases = 0;
    setCreditHoldStoreForTests({
      reserve: async () => { throw new RedisNotConfiguredError(); },
      release: async () => { releases += 1; },
    });
    await captureErrors(async () => {
      await withCreditHoldScope(async () => {
        expect((await validateCredits(auth(10), 4)).ok).toBe(true);
      });
    });
    await settle();
    expect(releases).toBe(0);
  });
});

describe('CreditHold ordering', () => {
  test('a release issued while the reservation is in flight still frees it', async () => {
    let finishReserve: (() => void) | undefined;
    const slow: CreditHoldStore = {
      reserve: (request: ReserveHoldRequest) => new Promise<ReserveHoldResult>((resolve) => {
        finishReserve = () => { void store.reserve(request).then(resolve); };
      }),
      release: (account, holdId) => store.release(account, holdId),
    };
    setCreditHoldStoreForTests(slow);

    const hold = new CreditHold(auth(10), 60_000);
    const reserving = hold.reserve(1, 5);
    await Bun.sleep(0);
    // Release before the reservation lands.
    const releasing = hold.release();
    finishReserve!();
    expect((await reserving).kind).toBe('granted');
    await releasing;
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    expect(store.calls.map((call) => call.op)).toEqual(['reserve', 'release']);
  });

  test('release is idempotent and only calls the store once', async () => {
    const { hold } = await reserveSessionHold(auth(10), 1, 5);
    await Promise.all([hold.release(), hold.release(), hold.release()]);
    expect(store.calls.filter((call) => call.op === 'release')).toHaveLength(1);
  });

  test('requestHoldFor is undefined outside a scope', () => {
    expect(requestHoldFor(auth(10))).toBeUndefined();
  });
});
