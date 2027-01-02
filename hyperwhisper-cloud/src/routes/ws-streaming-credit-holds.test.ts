// Live sessions share the balance through a credit hold (#2008): the upgrade
// holds five minutes of the vendor's rate, the session tops the hold up as its
// metering crosses it, and a refused top-up ends the session. Driven through
// the real Deepgram preflight and socket handlers; the store is the in-memory
// twin of the Lua script, and only `../lib/redis` and the sockets are faked.

import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import type { Context } from 'hono';
import type { WSMessageReceive } from 'hono/ws';
import { computeDeepgramTranscriptionCost, creditsForCost } from '../lib/cost-calculator';
import { createMemoryCreditHoldStore, type MemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import type { AuthContext } from '../middleware/auth';
import { FakeClientSocket, FakeStreamingTimers, FakeUpstreamSocketBase, fakeContext } from './ws-streaming-test-support';
import { parseStreamingLogCall } from './ws-streaming-test-logs';
import { stubEnv } from '../test-support/env';

let cachedLicenseValue: { isValid: boolean; credits: number; cachedAt: string } | null = null;

mock.module('../lib/redis', () => ({
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => cachedLicenseValue,
  cacheLicense: async () => {},
}));

const { DEEPGRAM_VENDOR, createStreamingEvents, wsStreamingPreflight } = await import('./ws-streaming-deepgram');
const { MAX_SESSION_DURATION_MS, MAX_SESSION_IDLE_MS, createStreamingEventsFor } = await import('./ws-streaming-shared');
const { drainPendingDeductions } = await import('../middleware/credits');
const {
  drainPendingHoldReleases,
  reserveSessionHold,
  setCreditHoldStoreForTests,
} = await import('../middleware/credit-holds');
type CreditHold = Awaited<ReturnType<typeof reserveSessionHold>>['hold'];

const ACCOUNT = 'acct-live-holds';
const BYTES_PER_SECOND = 16000 * 2;
/** Five minutes of Nova-3, the block a session holds at open and per top-up. */
const BLOCK = creditsForCost(computeDeepgramTranscriptionCost(300));

const originalFetch = globalThis.fetch;
const originalWebSocket = globalThis.WebSocket;
let restoreApiKey: () => void;
const originalLog = console.log;
const originalWarn = console.warn;

let store: MemoryCreditHoldStore;
let charges: number[];
let logLines: Array<{ event: string; details: Record<string, unknown> }>;
let shortfalls: Array<Record<string, unknown>>;
const upstreamSockets: FakeUpstreamSocket[] = [];

class FakeUpstreamSocket extends FakeUpstreamSocketBase {
  constructor(url: string, protocols?: string | string[]) {
    super(url, protocols);
    upstreamSockets.push(this);
  }
}

/** The shared client fake plus the error frames these tests assert on. */
class HoldsClientSocket extends FakeClientSocket {
  errors(): unknown[] {
    return this.messagesOfType('error');
  }
}

function auth(credits: number): AuthContext {
  return { identifier: ACCOUNT, licenseKey: ACCOUNT, credits };
}

function holdContext(sessionAuth: AuthContext, hold: CreditHold | undefined): Context {
  return fakeContext(sessionAuth, `https://transcribe.example/ws/streaming-deepgram?account_key=${ACCOUNT}`, { wsCreditHold: hold });
}

function second(): MessageEvent<WSMessageReceive> {
  return { data: new ArrayBuffer(BYTES_PER_SECOND) } as MessageEvent<WSMessageReceive>;
}

/** Let a top-up's store round trip land. */
async function tick(): Promise<void> {
  for (let i = 0; i < 5; i += 1) await Promise.resolve();
  await Bun.sleep(0);
}

async function openSession(sessionAuth: AuthContext, hold: CreditHold) {
  const events = createStreamingEvents(holdContext(sessionAuth, hold));
  const client = new HoldsClientSocket();
  events.onOpen(new Event('open'), client);
  const upstream = upstreamSockets[upstreamSockets.length - 1]!;
  upstream.handshake();
  return { events, client, upstream };
}

async function settle(): Promise<void> {
  await drainPendingDeductions(2000);
  await drainPendingHoldReleases(2000);
}

/** Another session or request on the same key, holding `credits`. */
async function holdElsewhere(credits: number, balance: number): Promise<void> {
  await store.reserve({
    account: ACCOUNT, holdId: 'elsewhere', minMilli: credits * 1000, maxMilli: credits * 1000,
    balanceMilli: balance * 1000, nowMs: Date.now(), ttlMs: 60_000,
  });
}

beforeEach(() => {
  store = createMemoryCreditHoldStore();
  setCreditHoldStoreForTests(store);
  charges = [];
  logLines = [];
  shortfalls = [];
  upstreamSockets.length = 0;
  cachedLicenseValue = { isValid: true, credits: 100, cachedAt: 'cached' };
  restoreApiKey = stubEnv('DEEPGRAM_API_KEY', 'test-deepgram-key');
  globalThis.WebSocket = FakeUpstreamSocket as unknown as typeof WebSocket;
  globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
    charges.push((JSON.parse(String(init?.body)) as { amount: number }).amount);
    return Response.json({ credits_remaining: 0 });
  }) as unknown as typeof fetch;
  console.log = (...args: unknown[]) => {
    if (typeof args[0] !== 'string') return;
    logLines.push(parseStreamingLogCall(args) ?? { event: args[0], details: {} });
  };
  console.warn = (...args: unknown[]) => {
    const first = args[0];
    if (typeof first === 'string' && first.includes('credits_shortfall')) {
      shortfalls.push(JSON.parse(first) as Record<string, unknown>);
      return;
    }
    originalWarn(...args);
  };
});

afterEach(async () => {
  await settle();
  console.log = originalLog;
  console.warn = originalWarn;
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
  globalThis.WebSocket = originalWebSocket;
  cachedLicenseValue = null;
  restoreApiKey();
});

describe('the upgrade preflight holds the first block', () => {
  function buildApp(): Hono {
    const app = new Hono();
    app.get('/ws/streaming-deepgram', wsStreamingPreflight, (c) => {
      const hold = c.get('wsCreditHold');
      return c.json({ heldCredits: hold?.heldCredits ?? null });
    });
    return app;
  }

  function upgrade(app: Hono): Promise<Response> {
    return Promise.resolve(app.request(`/ws/streaming-deepgram?account_key=${ACCOUNT}`, {
      headers: { Upgrade: 'websocket', 'Fly-Client-IP': '203.0.113.7' },
    }));
  }

  test('holds five minutes of the vendor rate when the balance covers it', async () => {
    const res = await upgrade(buildApp());
    expect(res.status).toBe(200);
    expect(BLOCK).toBeGreaterThan(20);
    expect(await res.json()).toEqual({ heldCredits: BLOCK });
    expect(store.outstandingMilli(ACCOUNT)).toBe(BLOCK * 1000);
  });

  test('holds what is left when that is less than a block but above the 30 s floor', async () => {
    cachedLicenseValue = { isValid: true, credits: 10, cachedAt: 'cached' };
    const res = await upgrade(buildApp());
    expect(await res.json()).toEqual({ heldCredits: 10 });
  });

  test('of concurrent upgrades on a balance that covers one floor, one opens and the rest get 402', async () => {
    // The 30 s floor is 2.8 credits; 4 credits covers one session, not two.
    cachedLicenseValue = { isValid: true, credits: 4, cachedAt: 'cached' };
    const app = buildApp();
    const results = await Promise.all(Array.from({ length: 5 }, () => upgrade(app)));
    const statuses = results.map((res) => res.status).sort();
    expect(statuses).toEqual([200, 402, 402, 402, 402]);
    const refused = results.find((res) => res.status === 402)!;
    expect(await refused.json()).toMatchObject({ error: 'Insufficient credits', credits_remaining: 0 });
    expect(logLines.filter((line) => line.event === 'ws_streaming.request_rejected')
      .every((line) => line.details.heldElsewhere === true)).toBe(true);
  });
});

describe('a live session tops its hold up', () => {
  test('grants the next block when metering reaches the hold, and the session keeps streaming', async () => {
    const sessionAuth = auth(100);
    // A one-credit hold is ten seconds of Nova-3.
    const { hold } = await reserveSessionHold(sessionAuth, 1, 1);
    const { events, client, upstream } = await openSession(sessionAuth, hold);

    for (let s = 0; s < 10; s += 1) events.onMessage(second());
    await tick();

    expect(hold.heldCredits).toBe(1 + BLOCK);
    expect(logLines.some((line) => line.event === 'ws_streaming.credit_topup')).toBe(true);
    for (let s = 0; s < 5; s += 1) events.onMessage(second());
    expect(client.errors()).toEqual([]);
    expect(upstream.closes).toEqual([]);

    await events.onClose();
    await settle();
    expect(charges).toEqual([creditsForCost(computeDeepgramTranscriptionCost(15))]);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a refused top-up ends the session with Credit balance exhausted', async () => {
    const sessionAuth = auth(100);
    await holdElsewhere(99, 100);
    const { hold } = await reserveSessionHold(sessionAuth, 1, 1);
    const { events, client, upstream } = await openSession(sessionAuth, hold);

    for (let s = 0; s < 10; s += 1) events.onMessage(second());
    await tick();

    expect(client.errors()).toEqual([{ type: 'error', message: 'Credit balance exhausted' }]);
    expect(upstream.closes).toEqual([{ code: 1000, reason: 'Credits exhausted' }]);
    const cutoff = logLines.find((line) => line.event === 'ws_streaming.credit_cutoff');
    expect(cutoff?.details).toMatchObject({ reason: 'topup_refused', heldCredits: 1 });

    await events.onClose();
    await settle();
    expect(charges).toEqual([1]);
    expect(shortfalls).toEqual([]);
    expect([...store.holds(ACCOUNT).keys()]).toEqual(['elsewhere']);
  });

  test('audio metered past the hold during the refused round trip is written off as credits_shortfall', async () => {
    const sessionAuth = auth(100);
    await holdElsewhere(99, 100);
    const { hold } = await reserveSessionHold(sessionAuth, 1, 1);
    const { events } = await openSession(sessionAuth, hold);

    // The eleventh second arrives before the top-up answer does.
    for (let s = 0; s < 11; s += 1) events.onMessage(second());
    await tick();
    await events.onClose();
    await settle();

    expect(charges).toEqual([1]);
    expect(shortfalls).toEqual([{
      event: 'credits_shortfall',
      source: 'cloud',
      reason: 'session_above_hold',
      endpoint: '/ws/streaming-deepgram',
      creditsUsed: 1.1,
      creditsCharged: 1,
      heldCredits: 1,
      shortfallCredits: 0.1,
    }]);
    const end = logLines.find((line) => line.event === 'ws_streaming.session_end');
    expect(end?.details).toMatchObject({ creditsUsed: 1, clampedToHeldCredits: 1 });
    expect([...store.holds(ACCOUNT).keys()]).toEqual(['elsewhere']);
  });

  test('a session that never reached the vendor bills nothing and releases its hold', async () => {
    const sessionAuth = auth(100);
    const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
    const events = createStreamingEvents(holdContext(sessionAuth, hold));
    events.onOpen(new Event('open'), new HoldsClientSocket());
    // No handshake.
    await events.onClose();
    await settle();

    expect(charges).toEqual([]);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('without Redis (a degraded hold) the session falls back to the balance seen at auth', async () => {
    setCreditHoldStoreForTests({
      reserve: async () => { throw new Error('upstash down'); },
      release: async () => { throw new Error('upstash down'); },
    });
    const originalError = console.error;
    console.error = () => {};
    try {
      const sessionAuth = auth(1);
      const { hold, outcome } = await reserveSessionHold(sessionAuth, 0.5, BLOCK);
      expect(outcome.kind).toBe('unavailable');
      const { events, client } = await openSession(sessionAuth, hold);
      for (let s = 0; s < 10; s += 1) events.onMessage(second());
      expect(client.errors()).toEqual([{ type: 'error', message: 'Credit balance exhausted' }]);
      await events.onClose();
      await settle();
      expect(charges).toEqual([1]);
    } finally {
      console.error = originalError;
    }
  });
});

// Issue #820: a session end whose charge the licence API refuses, or never
// answers, writes one `credits.deduction_failed` line keyed by the session.
describe('a dropped session charge logs credits.deduction_failed (#820)', () => {
  const failures = [
    {
      label: 'the licence API answers 500',
      answer: async (): Promise<Response> => Response.json({ error: 'boom' }, { status: 500 }),
      expected: { reason: 'http_error', status: 500 },
    },
    {
      label: 'the licence API fetch rejects',
      answer: async (): Promise<Response> => { throw new TypeError('fetch failed'); },
      expected: { reason: 'network_error', error: 'fetch failed' },
    },
  ];

  function licenceApiAnswers(answer: () => Promise<Response>): void {
    globalThis.fetch = mock(async (_input: RequestInfo | URL, init?: RequestInit) => {
      charges.push((JSON.parse(String(init?.body)) as { amount: number }).amount);
      return answer();
    }) as unknown as typeof fetch;
  }

  /** Stream ten seconds and end the session; `hold: undefined` is the pre-hold path. */
  async function streamTenSeconds(withHold: boolean) {
    const sessionAuth = auth(100);
    const hold = withHold ? (await reserveSessionHold(sessionAuth, 1, BLOCK)).hold : undefined;
    const events = createStreamingEvents(holdContext(sessionAuth, hold));
    const client = new HoldsClientSocket();
    events.onOpen(new Event('open'), client);
    upstreamSockets[upstreamSockets.length - 1]!.handshake();
    for (let s = 0; s < 10; s += 1) events.onMessage(second());
    await events.onClose();
    await settle();
    const ready = client.sent.map((raw) => JSON.parse(raw) as { type: string; sessionId?: string })
      .find((message) => message.type === 'ready');
    const lines = logLines.map((line) => line.event).filter((line) => line.includes('"credits.deduction_failed"'));
    return { sessionId: ready?.sessionId, lines };
  }

  for (const withHold of [true, false]) {
    for (const { label, answer, expected } of failures) {
      test(`${withHold ? 'with' : 'without'} a hold: ${label}`, async () => {
        licenceApiAnswers(answer);
        const errors: unknown[][] = [];
        const originalError = console.error;
        console.error = (...args: unknown[]) => { errors.push(args); };
        try {
          const { sessionId, lines } = await streamTenSeconds(withHold);

          expect(charges).toEqual([creditsForCost(computeDeepgramTranscriptionCost(10))]);
          expect(errors).toEqual([]);
          expect(lines).toHaveLength(1);
          expect(sessionId).toBeDefined();
          expect(JSON.parse(lines[0]!)).toMatchObject({
            event: 'credits.deduction_failed',
            requestId: sessionId,
            endpoint: '/ws/streaming-deepgram',
            creditsUsed: creditsForCost(computeDeepgramTranscriptionCost(10)),
            ...expected,
          });
          expect(lines[0]).not.toContain(ACCOUNT);
          expect(lines[0]).not.toContain('203.0.113.7');
          expect(store.outstandingMilli(ACCOUNT)).toBe(0);
        } finally {
          console.error = originalError;
        }
      });
    }

    test(`${withHold ? 'with' : 'without'} a hold: an accepted charge logs nothing`, async () => {
      const { lines } = await streamTenSeconds(withHold);
      expect(charges).toEqual([creditsForCost(computeDeepgramTranscriptionCost(10))]);
      expect(lines).toEqual([]);
    });
  }
});

// Issue #801: the keepalive ping, the hold renewal and the open deadline run on
// timers too slow to wait for (30 s, 2 min). They are driven through the
// `timers` seam of `createStreamingEventsFor` with a hand-fired fake clock.
describe('session timers (#801)', () => {
  const MINUTE = 60_000;
  let clock: FakeStreamingTimers;

  beforeEach(() => {
    clock = new FakeStreamingTimers();
  });

  function timedEvents(hold: CreditHold | undefined, sessionAuth: AuthContext = auth(100)) {
    return createStreamingEventsFor(DEEPGRAM_VENDOR, holdContext(sessionAuth, hold), clock.timers);
  }

  async function openTimedSession(hold: CreditHold | undefined, sessionAuth?: AuthContext) {
    const events = timedEvents(hold, sessionAuth);
    const client = new HoldsClientSocket();
    events.onOpen(new Event('open'), client);
    upstreamSockets[upstreamSockets.length - 1]!.handshake();
    return { events, client };
  }

  /** Count the session's calls to `hold.renew()`, still running the real one. */
  function countRenewals(hold: CreditHold): { count: number } {
    const calls = { count: 0 };
    const renew = hold.renew.bind(hold);
    hold.renew = () => {
      calls.count += 1;
      return renew();
    };
    return calls;
  }

  describe('keepalive ping', () => {
    test('sends exactly {"type":"ping"} every 30 s while the client socket is open', async () => {
      const { events, client } = await openTimedSession(undefined);
      expect(clock.intervals.map((timer) => timer.ms)).toEqual([30_000]);
      const before = client.sent.length;

      clock.tickInterval();
      expect(client.sent.slice(before)).toEqual(['{"type":"ping"}']);
      clock.tickInterval();
      expect(client.messagesOfType('ping')).toHaveLength(2);

      await events.onClose();
    });

    test('sends nothing to a client socket that is no longer open', async () => {
      const { events, client } = await openTimedSession(undefined);
      const before = client.sent.length;

      for (const state of [0, 2, 3]) {
        client.readyState = state;
        clock.tickInterval();
      }
      expect(client.sent.slice(before)).toEqual([]);

      await events.onClose();
    });

    test('the session end clears the interval it armed', async () => {
      const { events } = await openTimedSession(undefined);
      expect(clock.intervals[0]!.cleared).toBe(false);
      await events.onClose();
      expect(clock.intervals[0]!.cleared).toBe(true);
    });
  });

  describe('open deadline', () => {
    test('an upgrade whose socket never opens gives its hold back at 30 s', async () => {
      const sessionAuth = auth(100);
      const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
      timedEvents(hold, sessionAuth);
      expect(clock.timeouts.map((timer) => timer.ms)).toEqual([30_000]);
      expect(store.outstandingMilli(ACCOUNT)).toBe(BLOCK * 1000);

      clock.fireTimeout();
      await settle();

      expect(hold.released).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
      expect(charges).toEqual([]);
    });

    test('a socket that opened clears the deadline, and a late firing keeps the hold', async () => {
      const sessionAuth = auth(100);
      const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
      const { events } = await openTimedSession(hold, sessionAuth);
      expect(clock.timeouts[0]!.cleared).toBe(true);

      // A deadline already due when the socket opened still runs its callback.
      clock.timeouts[0]!.fn();
      await settle();
      expect(hold.released).toBe(false);
      expect(store.outstandingMilli(ACCOUNT)).toBe(BLOCK * 1000);

      await events.onClose();
    });

    test('a session that ends before its socket opens clears the deadline', async () => {
      const sessionAuth = auth(100);
      const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
      const events = timedEvents(hold, sessionAuth);
      await events.onClose();
      expect(clock.timeouts[0]!.cleared).toBe(true);
    });

    test('no hold, no deadline', () => {
      timedEvents(undefined);
      expect(clock.timeouts).toEqual([]);
    });
  });

  describe('time limits (#2637)', () => {
    /** Advance the clock one ping at a time, as the real interval does. */
    function pings(count: number, eachTick?: () => void): void {
      for (let i = 0; i < count; i += 1) {
        clock.nowMs += 30_000;
        eachTick?.();
        clock.tickInterval();
      }
    }

    async function openHeldSession() {
      const sessionAuth = auth(100);
      const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
      const session = await openTimedSession(hold, sessionAuth);
      return { ...session, hold, upstream: upstreamSockets[upstreamSockets.length - 1]! };
    }

    test('the limits are 120 s without audio and 60 min in total', () => {
      expect(MAX_SESSION_IDLE_MS).toBe(120_000);
      expect(MAX_SESSION_DURATION_MS).toBe(3_600_000);
    });

    test('no client audio for 120 s ends the session, and pongs do not count as audio', async () => {
      const { events, client, hold, upstream } = await openHeldSession();
      const pong = () => events.onMessage({ data: '{"type":"pong"}' } as MessageEvent<WSMessageReceive>);
      events.onMessage(second());
      upstream.deliver({ type: 'Results', is_final: true, channel: { alternatives: [{ transcript: 'kept words' }] } });

      pings(3, pong);
      expect(upstream.closes).toHaveLength(0);
      pings(1, pong);
      expect(upstream.closes).toEqual([{ code: 1000, reason: 'Client requested stop' }]);
      // Nothing after the limit is forwarded, metered or closed again.
      const forwarded = upstream.sent.length;
      events.onMessage(second());
      pings(1);
      expect(upstream.sent).toHaveLength(forwarded);
      expect(upstream.closes).toHaveLength(1);

      upstream.emit('close', { code: 1000 });
      await tick();
      await events.onClose();
      await settle();

      // The transcript, then the bill, then the close: no error frame.
      expect(client.messages().map((message) => message.type).filter((type) => type !== 'ping'))
        .toEqual(['ready', 'transcript', 'session_complete']);
      expect(client.closes).toEqual([{ code: 4002, reason: 'No audio received' }]);
      expect(charges).toEqual([creditsForCost(computeDeepgramTranscriptionCost(1))]);
      expect(hold.released).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    });

    test('a session that never sends audio ends and gives its hold back', async () => {
      const { client, hold, upstream } = await openHeldSession();

      pings(4);
      upstream.emit('close', { code: 1000 });
      await tick();
      await settle();

      expect(client.closes).toEqual([{ code: 4002, reason: 'No audio received' }]);
      expect(charges).toHaveLength(1);
      expect(hold.released).toBe(true);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    });

    test('60 min in total ends the session while audio keeps flowing', async () => {
      const { events, client, hold, upstream } = await openHeldSession();
      const speak = () => events.onMessage(second());

      pings(119, speak);
      expect(upstream.closes).toHaveLength(0);
      pings(1, speak);
      expect(upstream.closes).toEqual([{ code: 1000, reason: 'Client requested stop' }]);

      upstream.emit('close', { code: 1000 });
      await tick();
      await events.onClose();
      await settle();

      expect(client.errors()).toEqual([]);
      expect(client.messagesOfType('session_complete')).toHaveLength(1);
      expect(client.closes).toEqual([{ code: 4002, reason: 'Maximum session duration reached' }]);
      expect(charges).toEqual([creditsForCost(computeDeepgramTranscriptionCost(120))]);
      expect(hold.released).toBe(true);
    });
  });

  describe('hold renewal', () => {
    test('a session that meters slowly renews its hold once 2 min have passed, and not before', async () => {
      const sessionAuth = auth(100);
      const { hold } = await reserveSessionHold(sessionAuth, 1, BLOCK);
      const renewals = countRenewals(hold);
      const { events } = await openTimedSession(hold, sessionAuth);

      // One second of audio each time, so the idle limit does not end it.
      clock.nowMs += 2 * MINUTE - 1;
      events.onMessage(second());
      clock.tickInterval();
      expect(renewals.count).toBe(0);

      clock.nowMs += 1;
      clock.tickInterval();
      expect(renewals.count).toBe(1);

      // The renewal restarts the 2 min clock.
      clock.tickInterval();
      clock.nowMs += 2 * MINUTE - 1;
      events.onMessage(second());
      clock.tickInterval();
      expect(renewals.count).toBe(1);
      clock.nowMs += 1;
      clock.tickInterval();
      expect(renewals.count).toBe(2);

      await tick();
      expect(hold.heldCredits).toBe(BLOCK);
      expect(hold.released).toBe(false);
      await events.onClose();
    });

    test('no renewal while a top-up is in flight, and a landed top-up restarts the clock', async () => {
      const sessionAuth = auth(100);
      // A one-credit hold is ten seconds of Nova-3: ten seconds asks for a top-up.
      const { hold } = await reserveSessionHold(sessionAuth, 1, 1);
      const renewals = countRenewals(hold);
      const { events } = await openTimedSession(hold, sessionAuth);

      clock.nowMs += 2 * MINUTE;
      for (let s = 0; s < 10; s += 1) events.onMessage(second());
      clock.tickInterval();
      expect(renewals.count).toBe(0);

      await tick();
      expect(hold.heldCredits).toBe(1 + BLOCK);
      clock.tickInterval();
      expect(renewals.count).toBe(0);

      clock.nowMs += 2 * MINUTE - 1;
      clock.tickInterval();
      expect(renewals.count).toBe(0);
      clock.nowMs += 1;
      clock.tickInterval();
      expect(renewals.count).toBe(1);

      await tick();
      await events.onClose();
    });

    test('a session with no hold, or a degraded one, never renews', async () => {
      const { events } = await openTimedSession(undefined);
      clock.nowMs += 10 * MINUTE;
      clock.tickInterval();
      await events.onClose();

      setCreditHoldStoreForTests({
        reserve: async () => { throw new Error('upstash down'); },
        release: async () => { throw new Error('upstash down'); },
      });
      const originalError = console.error;
      console.error = () => {};
      try {
        const sessionAuth = auth(100);
        const { hold } = await reserveSessionHold(sessionAuth, 0.5, BLOCK);
        expect(hold.degraded).toBe(true);
        const renewals = countRenewals(hold);
        clock = new FakeStreamingTimers();
        const degraded = await openTimedSession(hold, sessionAuth);
        clock.nowMs += 10 * MINUTE;
        clock.tickInterval();
        expect(renewals.count).toBe(0);
        await degraded.events.onClose();
        await settle();
      } finally {
        console.error = originalError;
      }
    });
  });
});
