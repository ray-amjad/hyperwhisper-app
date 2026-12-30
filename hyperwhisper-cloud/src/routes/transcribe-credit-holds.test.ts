// Issue #2008: concurrent requests on one key must not together spend more than
// its balance. Every request below goes through the real route — real auth, real
// `validateCredits`, real `deductCredits` — with only the edges faked: the
// licence cache (`../lib/redis`), the upstreams and licence API (`fetch`), and
// the hold store, an in-memory twin of the Lua script
// (`lib/credit-hold-store-memory.ts`, checked against a real redis-server in
// `lib/credit-hold-store.test.ts`).

import { afterEach, beforeEach, describe, expect, mock, test } from 'bun:test';
import { Hono } from 'hono';
import { creditsForCost } from '../lib/cost-calculator';
import { computeLLMChatCost } from '../lib/llm-models';
import { pcm16Wav } from '../test-support/wav';
import { opusOgg } from '../test-support/ogg';
import { createMemoryCreditHoldStore, type MemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import type { CreditHoldStore } from '../lib/credit-hold-store';
import { saveEnv, stubEnv } from '../test-support/env';

let cachedCredits = 1000;
/** The `credit_pool_id` each key's cached licence carries (#2026); none by default. */
let poolIdByKey: Record<string, string> = {};
mock.module('../lib/redis', () => ({
  // Full export surface: a partial redis mock is process-wide in bun and breaks
  // every suite that loads after this one.
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async (key: string) => ({
    isValid: true,
    credits: cachedCredits,
    cachedAt: 'cached',
    ...(poolIdByKey[key] ? { creditPoolId: poolIdByKey[key] } : {}),
  }),
  cacheLicense: async () => {},
}));

const { transcribeRoute } = await import('./transcribe');
const { postProcessRoute } = await import('./post-process');
const { drainPendingDeductions } = await import('../middleware/credits');
const { estimateCreditsForProviderFallbacks } = await import('./transcribe-audio');
const { drainPendingHoldReleases, setCreditHoldStoreForTests } = await import('../middleware/credit-holds');

const originalFetch = globalThis.fetch;
let restoreMetaKey: () => void;
const restoreGroqKey = saveEnv('GROQ_API_KEY');

const ACCOUNT = 'test-license';
// One minute of canonical Meta Muse audio reserves (and bills) exactly 3 credits.
const ONE_REQUEST_CREDITS = 3;

function buildApp(): Hono {
  const app = new Hono();
  app.post('/transcribe', transcribeRoute);
  app.post('/post-process', postProcessRoute);
  return app;
}

function metaMinuteRequest(accountKey: string = ACCOUNT): Request {
  const audio = new Uint8Array(pcm16Wav(60));
  return new Request(`http://localhost/transcribe?account_key=${accountKey}&language=en`, {
    method: 'POST',
    headers: {
      'Content-Type': 'audio/wav',
      'Content-Length': String(audio.byteLength),
      'X-STT-Provider': 'meta',
      'X-STT-Model': 'muse-voice-transcribe-1.0',
    },
    body: audio,
  });
}

interface Charge { license_key: string; amount: number }

let store: MemoryCreditHoldStore;
let charges: Charge[];
/** What the Meta upstream does with each call. Default: a slow, successful minute. */
let metaUpstream: () => Promise<Response>;
let upstreamCalls: number;

function slowMetaSuccess(): Promise<Response> {
  // Slow enough that every concurrent request is past its credit check while
  // the first one is still being transcribed.
  return new Promise((resolve) => setTimeout(() => {
    resolve(Response.json({ transcript: 'served', audioDurationMs: 60_000, turns: [] }));
  }, 25));
}

async function settle(): Promise<void> {
  await drainPendingDeductions(2000);
  await drainPendingHoldReleases(2000);
}

beforeEach(() => {
  cachedCredits = 1000;
  poolIdByKey = {};
  charges = [];
  upstreamCalls = 0;
  metaUpstream = slowMetaSuccess;
  store = createMemoryCreditHoldStore();
  setCreditHoldStoreForTests(store);
  restoreMetaKey = stubEnv('META_MODEL_API_KEY', 'test-meta-key');
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url === 'https://api.meta.ai/v1/asr/transcribe') {
      upstreamCalls += 1;
      return metaUpstream();
    }
    if (url.includes('/api/license/credits')) {
      const charge = JSON.parse(String(init?.body)) as Charge;
      charges.push(charge);
      return Response.json({ credits_remaining: Math.max(0, cachedCredits - charge.amount) });
    }
    throw new Error(`Unexpected fetch: ${url}`);
  }) as unknown as typeof fetch;
});

afterEach(async () => {
  await settle();
  setCreditHoldStoreForTests(null);
  globalThis.fetch = originalFetch;
  restoreMetaKey();
  restoreGroqKey();
});

describe('concurrent /transcribe on a balance that covers one request (#2008)', () => {
  test('exactly one is served; the rest get the insufficient-credits response', async () => {
    // Covers one 3-credit minute, not two.
    cachedCredits = 4;
    const app = buildApp();
    const N = 6;

    const responses = await Promise.all(
      Array.from({ length: N }, () => app.fetch(metaMinuteRequest())),
    );
    await settle();

    const served = responses.filter((response) => response.status === 200);
    const refused = responses.filter((response) => response.status === 402);
    expect(served).toHaveLength(1);
    expect(refused).toHaveLength(N - 1);
    for (const response of refused) {
      const body = await response.json() as { error: string; credits_remaining: number };
      expect(body.error).toBe('Insufficient credits');
      // What the balance had left once the other holds were counted: 1 after
      // the served request's exact hold, or 0 for a request refused its
      // pre-buffer floor while two floors were held (#2483).
      expect(body.credits_remaining).toBeLessThanOrEqual(1);
    }
    // Only the served request reached the vendor, and only it was charged.
    expect(upstreamCalls).toBe(1);
    expect(charges).toEqual([expect.objectContaining({ license_key: ACCOUNT, amount: ONE_REQUEST_CREDITS })]);
    // And nothing is left held once it settled.
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a balance that covers two serves two, never more', async () => {
    cachedCredits = 6;
    const app = buildApp();

    const responses = await Promise.all(
      Array.from({ length: 5 }, () => app.fetch(metaMinuteRequest())),
    );
    await settle();

    expect(responses.filter((response) => response.status === 200)).toHaveLength(2);
    expect(responses.filter((response) => response.status === 402)).toHaveLength(3);
    expect(charges.reduce((sum, charge) => sum + charge.amount, 0)).toBe(6);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('the credits come back once a request ends, so the next one is served', async () => {
    cachedCredits = 4;
    const app = buildApp();

    expect((await app.fetch(metaMinuteRequest())).status).toBe(200);
    await settle();
    expect((await app.fetch(metaMinuteRequest())).status).toBe(200);
    await settle();

    expect(charges).toHaveLength(2);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });
});

describe('concurrent /transcribe across one user\'s keys (#2026)', () => {
  const KEY_A = 'test-license-a';
  const KEY_B = 'test-license-b';
  const POOL = 'a'.repeat(64);

  test('two keys reporting one credit_pool_id share one balance: exactly one is served', async () => {
    // Each key's cache reports the user's pooled balance, which covers one minute.
    cachedCredits = 4;
    poolIdByKey = { [KEY_A]: POOL, [KEY_B]: POOL };
    const app = buildApp();

    const responses = await Promise.all([
      app.fetch(metaMinuteRequest(KEY_A)),
      app.fetch(metaMinuteRequest(KEY_B)),
      app.fetch(metaMinuteRequest(KEY_A)),
      app.fetch(metaMinuteRequest(KEY_B)),
    ]);
    await settle();

    expect(responses.filter((response) => response.status === 200)).toHaveLength(1);
    expect(responses.filter((response) => response.status === 402)).toHaveLength(3);
    expect(upstreamCalls).toBe(1);
    expect(charges).toHaveLength(1);
    // Every hold was taken on the pool, never on a key.
    expect(new Set(store.calls.map((call) => call.account))).toEqual(new Set([`pool:${POOL}`]));
    expect(store.outstandingMilli(`pool:${POOL}`)).toBe(0);
  });

  test('without a credit_pool_id each key keeps its own holds, as before', async () => {
    cachedCredits = 4;
    const app = buildApp();

    const responses = await Promise.all([
      app.fetch(metaMinuteRequest(KEY_A)),
      app.fetch(metaMinuteRequest(KEY_B)),
    ]);
    await settle();

    expect(responses.map((response) => response.status)).toEqual([200, 200]);
    expect(new Set(store.calls.map((call) => call.account))).toEqual(new Set([KEY_A, KEY_B]));
  });

  test('two users on different pools do not share a balance', async () => {
    cachedCredits = 4;
    poolIdByKey = { [KEY_A]: POOL, [KEY_B]: 'b'.repeat(64) };
    const app = buildApp();

    const responses = await Promise.all([
      app.fetch(metaMinuteRequest(KEY_A)),
      app.fetch(metaMinuteRequest(KEY_B)),
    ]);
    await settle();

    expect(responses.map((response) => response.status)).toEqual([200, 200]);
  });
});

describe('a hold is released on every way a request ends (#2008)', () => {
  test('the upstream fails: no charge, and the hold is released', async () => {
    metaUpstream = async () => new Response('upstream down', { status: 503 });

    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBeGreaterThanOrEqual(500);
    expect(charges).toEqual([]);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
    expect(store.calls.filter((call) => call.op === 'release')).toHaveLength(1);
  });

  test('the upstream throws: no charge, and the hold is released', async () => {
    metaUpstream = async () => { throw new TypeError('fetch failed'); };

    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBeGreaterThanOrEqual(500);
    expect(charges).toEqual([]);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('the licence API refuses the charge: the hold is still released', async () => {
    const baseFetch = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('/api/license/credits')) {
        return Response.json({ error: 'boom' }, { status: 500 });
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;

    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBe(200);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a request refused for credits leaves nothing held', async () => {
    cachedCredits = 4;
    // Another request already holds most of the balance.
    await store.reserve({
      account: ACCOUNT, holdId: 'other', minMilli: 2000, maxMilli: 2000,
      balanceMilli: 4000, nowMs: Date.now(), ttlMs: 60_000,
    });

    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBe(402);
    expect(upstreamCalls).toBe(0);
    expect([...store.holds(ACCOUNT).keys()]).toEqual(['other']);
  });

  test('an expired hold no longer counts against the balance', async () => {
    cachedCredits = 4;
    // A hold left behind by a request that never released it (a crashed machine).
    await store.reserve({
      account: ACCOUNT, holdId: 'leaked', minMilli: 3000, maxMilli: 3000,
      balanceMilli: 4000, nowMs: Date.now() - 60 * 60_000, ttlMs: 60_000,
    });

    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBe(200);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });
});

describe('Redis unavailable fails open (#2008)', () => {
  test('a store error serves the request on the cached-balance rule and logs it', async () => {
    const failing: CreditHoldStore = {
      reserve: async () => { throw new Error('upstash: connection refused'); },
      release: async () => {},
    };
    setCreditHoldStoreForTests(failing);
    const errors: string[] = [];
    const originalError = console.error;
    console.error = (...args: unknown[]) => { errors.push(args.map(String).join(' ')); };
    try {
      const response = await buildApp().fetch(metaMinuteRequest());
      await settle();
      expect(response.status).toBe(200);
    } finally {
      console.error = originalError;
    }
    expect(charges).toHaveLength(1);
    const line = errors.find((entry) => entry.includes('credits_hold.unavailable'));
    expect(line).toBeDefined();
    expect(JSON.parse(line!)).toMatchObject({ operation: 'reserve', reason: 'store_error', failOpen: true });
    expect(line).not.toContain(ACCOUNT);
  });
});

describe('concurrent /post-process shares the same hold rule (#2008)', () => {
  test.each([
    { credits: 1.5, prompt: 'Clean it up.', input: 24 },
    { credits: 1000, prompt: 'Clean it up.', input: 24 },
    { credits: 1000, prompt: '1 '.repeat(1000), input: 1024 },
  ])('Gemini reserves the full output including thinking with $credits credits and $input inputs', async ({ credits, prompt, input }) => {
    const restore = stubEnv('GEMINI_API_KEY', 'test-key');
    cachedCredits = credits;
    const baseFetch = globalThis.fetch;
    let held = 0;
    let limit = 0;
    const usage = { prompt_tokens: input, completion_tokens: 5, total_tokens: input + 5 + 3000 };
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (!String(input).includes('generativelanguage')) return baseFetch(input, init);
      upstreamCalls++;
      held = store.outstandingMilli(ACCOUNT) / 1000;
      limit = JSON.parse(String(init?.body)).max_tokens;
      return Response.json({ choices: [{ message: { content: 'Cleaned.' }, finish_reason: 'stop' }], usage });
    }) as unknown as typeof fetch;
    try {
      const body = JSON.stringify({ account_key: ACCOUNT, text: 'raw text', prompt });
      const response = await buildApp().request('/post-process', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'Content-Length': String(body.length), 'X-LLM-Provider': 'gemini' },
        body,
      });
      await settle();
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
      if (credits === 1.5) {
        expect(response.status).toBe(402);
        expect(upstreamCalls).toBe(0);
        expect(charges).toHaveLength(0);
      } else {
        expect(response.status).toBe(200);
        expect(limit).toBeGreaterThanOrEqual(3005);
        const price = (total_tokens: number) => creditsForCost(computeLLMChatCost('gemini', 'gemini-3.8-flash', { ...usage, total_tokens }));
        expect(held).toBeGreaterThanOrEqual(price(usage.prompt_tokens + limit));
        expect(charges.map((charge) => charge.amount)).toEqual([price(usage.total_tokens)]);
      }
    } finally {
      restore();
    }
  });

  test.each<[string, number, number, number, number]>([
    // A failed Groq call costs nothing. A leaked reply already cost 7.5 credits.
    ['fallback', 8, 402, 0, 0],
    ['fallback', 12, 200, 11_100, 11],
    ['leakage', 12, 200, 0, 7.5],
    ['leakage', 20, 200, 18_600, 18.5],
  ])('%s with %i credits covers the full cost before calling Cerebras', async (reason, credits, status, held, charged) => {
    process.env.GROQ_API_KEY = 'test-groq-key';
    const restore = stubEnv('CEREBRAS_API_KEY', 'test-cerebras-key');
    cachedCredits = credits;
    const baseFetch = globalThis.fetch;
    const holds: number[] = [];
    const reply = (content: string) => Response.json({
      choices: [{ message: { content }, finish_reason: 'stop' }],
      usage: { prompt_tokens: 10_000, completion_tokens: 10_000, total_tokens: 20_000 },
    });
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('api.groq.com')) {
        return reason === 'fallback' ? new Response('busy', { status: 429 }) : reply('--TRANSCRIPT--');
      }
      if (String(input).includes('api.cerebras.ai')) {
        holds.push(store.outstandingMilli(ACCOUNT));
        return reply('Cleaned.');
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;
    try {
      const text = 'a'.repeat(40_000);
      const body = JSON.stringify({ account_key: ACCOUNT, text, prompt: 'Clean it up.' });
      const response = await buildApp().request('/post-process', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'Content-Length': String(body.length), 'X-LLM-Provider': 'groq' },
        body,
      });
      await settle();
      expect(response.status).toBe(status);
      expect(holds).toEqual(held ? [held] : []);
      expect(charges.map((charge) => charge.amount)).toEqual(charged ? [charged] : []);
      expect(store.outstandingMilli(ACCOUNT)).toBe(0);
      if (status === 200) expect(await response.json()).toMatchObject({ corrected: held ? 'Cleaned.' : text });
    } finally {
      restore();
    }
  });

  test.each<[string, number]>([
    ['raw text', 1.5], // The 1-credit floor still applies to small requests.
    ['a'.repeat(40_000), 10], // About 7.5 credits at Groq's input and output rates.
  ])('a balance that covers one post-process serves one', async (text, credits) => {
    process.env.GROQ_API_KEY = 'test-groq-key';
    cachedCredits = credits;
    let llmCalls = 0;
    const baseFetch = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('api.groq.com')) {
        llmCalls += 1;
        await new Promise((resolve) => setTimeout(resolve, 25));
        return Response.json({
          choices: [{ message: { content: '<clean>Cleaned text.</clean>' }, finish_reason: 'stop' }],
          usage: { prompt_tokens: 10, completion_tokens: 5 },
        });
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;

    const app = buildApp();
    const body = JSON.stringify({ account_key: ACCOUNT, text, prompt: 'Clean it up.' });
    const responses = await Promise.all(Array.from({ length: 4 }, () => app.fetch(new Request('http://localhost/post-process', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Content-Length': String(Buffer.byteLength(body)),
        'X-LLM-Provider': 'groq',
      },
      body,
    }))));
    await settle();

    expect(responses.filter((response) => response.status === 402)).toHaveLength(3);
    expect(responses.filter((response) => response.status === 200)).toHaveLength(1);
    expect(llmCalls).toBe(1);
    expect(charges).toHaveLength(1);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });
});

// A charge above the hold is capped at what the hold can cover, so the credits a
// response reports have to be that capped number, not the metered one: before,
// each route priced the cost again for its header and body and told the client
// about credits that were never charged.
describe('a response reports the credits actually charged', () => {
  test('/transcribe above its hold, with the balance short: header and body say what was charged', async () => {
    // The upload reserves one minute (3 credits); the upstream bills two (6).
    // The balance covers 4, so 4 are charged and 2 written off.
    cachedCredits = 4;
    metaUpstream = async () => Response.json({ transcript: 'served', audioDurationMs: 120_000, turns: [] });
    const response = await buildApp().fetch(metaMinuteRequest());
    await settle();

    expect(response.status).toBe(200);
    expect(charges).toEqual([expect.objectContaining({ amount: 4 })]);
    expect(response.headers.get('X-Credits-Used')).toBe('4.0');
    const body = await response.json() as { cost: { credits: number } };
    expect(body.cost.credits).toBe(4);
  });

  test('/post-process above its hold, with the balance short: header and body say what was charged', async () => {
    process.env.GROQ_API_KEY = 'test-groq-key';
    // The estimate holds 1 credit; the LLM bills far more; the balance has 1.5.
    cachedCredits = 1.5;
    const baseFetch = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('api.groq.com')) {
        return Response.json({
          choices: [{ message: { content: '<clean>Cleaned text.</clean>' }, finish_reason: 'stop' }],
          usage: { prompt_tokens: 100_000, completion_tokens: 100_000, total_tokens: 200_000 },
        });
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;

    const body = JSON.stringify({ account_key: ACCOUNT, text: 'raw text', prompt: 'Clean it up.' });
    const response = await buildApp().fetch(new Request('http://localhost/post-process', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Content-Length': String(Buffer.byteLength(body)),
        'X-LLM-Provider': 'groq',
      },
      body,
    }));
    await settle();

    expect(response.status).toBe(200);
    expect(charges).toEqual([expect.objectContaining({ amount: 1.5 })]);
    expect(response.headers.get('X-Credits-Used')).toBe('1.5');
    const json = await response.json() as { cost: { credits: number } };
    expect(json.cost.credits).toBe(1.5);
  });
});

// Issue #820: a charge the licence API refuses, or never answers, is free usage.
// `deductCredits` still resolves, so each charge site writes one structured
// `credits.deduction_failed` line against its request instead.
describe('a dropped charge logs credits.deduction_failed (#820)', () => {
  const POST_PROCESS_TEXT = 'raw text the user dictated';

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

  /** Route the licence API write through `answer`; every other call keeps its stub. */
  function licenceApiAnswers(answer: () => Promise<Response>): void {
    const baseFetch = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('/api/license/credits')) return answer();
      return baseFetch(input, init);
    }) as unknown as typeof fetch;
  }

  /** A Groq completion; `content: undefined` has no text, so extraction throws. */
  function groqAnswers(content: string | undefined): void {
    process.env.GROQ_API_KEY = 'test-groq-key';
    const baseFetch = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('api.groq.com')) {
        return Response.json({
          choices: [{ message: content === undefined ? {} : { content }, finish_reason: 'stop' }],
          usage: { prompt_tokens: 1000, completion_tokens: 500 },
        });
      }
      return baseFetch(input, init);
    }) as unknown as typeof fetch;
  }

  function postProcessRequest(): Request {
    const body = JSON.stringify({ account_key: ACCOUNT, text: POST_PROCESS_TEXT, prompt: 'Clean it up.' });
    return new Request('http://localhost/post-process', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Content-Length': String(Buffer.byteLength(body)),
        'X-LLM-Provider': 'groq',
        'Fly-Client-IP': '203.0.113.9',
      },
      body,
    });
  }

  /**
   * Run one request to the end of its deduction, returning its response, the
   * `credits.deduction_failed` lines it wrote (raw), and anything that reached
   * a call site's `.catch(console.error)`.
   */
  async function capture(request: Request) {
    const lines: string[] = [];
    const errors: unknown[][] = [];
    const original = { log: console.log, warn: console.warn, error: console.error };
    console.log = (...args: unknown[]) => {
      if (typeof args[0] === 'string' && args[0].includes('"credits.deduction_failed"')) lines.push(args[0]);
    };
    console.warn = () => {};
    console.error = (...args: unknown[]) => { errors.push(args); };
    try {
      const response = await buildApp().fetch(request);
      await settle();
      return { response, lines, errors };
    } finally {
      Object.assign(console, original);
    }
  }

  function expectOneEvent(
    { response, lines, errors }: Awaited<ReturnType<typeof capture>>,
    endpoint: string,
    creditsUsed: number,
    expected: Record<string, unknown>,
  ): void {
    expect(errors).toEqual([]);
    expect(lines).toHaveLength(1);
    const entry = JSON.parse(lines[0]!) as Record<string, unknown>;
    expect(entry).toMatchObject({
      event: 'credits.deduction_failed',
      requestId: response.headers.get('X-Request-ID'),
      endpoint,
      creditsUsed,
      ...expected,
    });
    if (expected.reason === 'network_error') expect(entry).not.toHaveProperty('status');
    for (const secret of [ACCOUNT, '203.0.113.9', POST_PROCESS_TEXT]) expect(lines[0]).not.toContain(secret);
  }

  for (const { label, answer, expected } of failures) {
    test(`/transcribe: ${label}`, async () => {
      licenceApiAnswers(answer);
      const request = metaMinuteRequest();
      request.headers.set('Fly-Client-IP', '203.0.113.9');
      const result = await capture(request);

      expect(result.response.status).toBe(200);
      expectOneEvent(result, '/transcribe', ONE_REQUEST_CREDITS, expected);
    });

    test(`/post-process: ${label}`, async () => {
      groqAnswers('<clean>Cleaned text.</clean>');
      licenceApiAnswers(answer);
      const result = await capture(postProcessRequest());

      expect(result.response.status).toBe(200);
      const body = await result.response.json() as { cost: { credits: number } };
      expectOneEvent(result, '/post-process', body.cost.credits, expected);
    });

    test(`/post-process with no extractable text: ${label}`, async () => {
      groqAnswers(undefined);
      licenceApiAnswers(answer);
      const result = await capture(postProcessRequest());

      // The extract-failed path still bills the LLM call, then 500s.
      expect(result.response.status).toBe(500);
      const body = await result.response.json() as { requestId?: string };
      expect(result.lines).toHaveLength(1);
      const entry = JSON.parse(result.lines[0]!) as Record<string, unknown>;
      expect(entry.requestId).toBe(body.requestId!);
      expect(entry).toMatchObject({ endpoint: '/post-process', ...expected });
      expect(entry.creditsUsed).toBeGreaterThan(0);
      expect(result.errors).toEqual([]);
      for (const secret of [ACCOUNT, '203.0.113.9', POST_PROCESS_TEXT]) expect(result.lines[0]).not.toContain(secret);
    });
  }

  test('a charge the licence API accepts logs nothing', async () => {
    const transcribed = await capture(metaMinuteRequest());
    groqAnswers('<clean>Cleaned text.</clean>');
    const postProcessed = await capture(postProcessRequest());
    groqAnswers(undefined);
    const extractFailed = await capture(postProcessRequest());

    expect([transcribed.response.status, postProcessed.response.status, extractFailed.response.status])
      .toEqual([200, 200, 500]);
    expect(charges).toHaveLength(3);
    expect([...transcribed.lines, ...postProcessed.lines, ...extractFailed.lines]).toEqual([]);
  });
});

// Issue #2483: the default route used to reserve Content-Length at 64 kbps, so
// an hour of 8 kbps Opus (3.6 MB) was held as 450 s. It now holds the duration
// read from the container. The grok chain prices its hold at its costliest
// fallback, so the balance here is what half an hour on it reserves: more than
// the old 450 s hold, less than the real hour.
describe('the default route holds credits for the decoded duration (#2483)', () => {
  let restoreXaiKey: () => void;
  let xaiCalls: number;
  const halfHourCredits = estimateCreditsForProviderFallbacks({ sizeBytes: 0, provider: 'grok', medical: false, language: 'en', exactAudioSeconds: 1800 });

  beforeEach(() => {
    restoreXaiKey = stubEnv('XAI_API_KEY', 'test-xai-key');
    xaiCalls = 0;
    const licenceAndMeta = globalThis.fetch;
    globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).includes('api.x.ai')) {
        xaiCalls += 1;
        return Response.json({ text: 'served', duration: 3, request_id: 'xai-1' });
      }
      return licenceAndMeta(input, init);
    }) as unknown as typeof fetch;
  });

  afterEach(() => {
    restoreXaiKey();
  });

  function grokRequest(audio: ArrayBuffer, contentType = 'audio/ogg'): Request {
    const body = new Uint8Array(audio);
    return new Request(`http://localhost/transcribe?account_key=${ACCOUNT}&language=en`, {
      method: 'POST',
      headers: { 'Content-Type': contentType, 'Content-Length': String(body.byteLength), 'X-STT-Provider': 'grok' },
      body,
    });
  }

  test('a half-hour balance is refused an hour of 8 kbps Opus', async () => {
    cachedCredits = halfHourCredits;
    expect(estimateCreditsForProviderFallbacks({ sizeBytes: 0, provider: 'grok', medical: false, language: 'en', exactAudioSeconds: 450 })).toBeLessThan(halfHourCredits);
    const audio = opusOgg({ seconds: 3600 });
    expect(audio.byteLength).toBeLessThan(4_000_000);

    const response = await buildApp().fetch(grokRequest(audio));
    await settle();

    expect(response.status).toBe(402);
    const body = await response.json() as { error: string; credits_required?: number };
    expect(body.error).toBe('Insufficient credits');
    expect(xaiCalls).toBe(0);
    expect(charges).toEqual([]);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('the same balance is refused an hour of unknown low-bitrate audio (8 kbps fallback)', async () => {
    cachedCredits = halfHourCredits;
    const response = await buildApp().fetch(grokRequest(new Uint8Array(3_600_000).fill(0x5A).buffer, 'audio/webm'));
    await settle();

    expect(response.status).toBe(402);
    expect(xaiCalls).toBe(0);
  });

  test('concurrent large uploads on a small balance are refused before their bodies are read', async () => {
    // A balance that covers one 4 MB upload's pre-buffer floor, not two.
    const sizeBytes = 4_000_000;
    const floorCredits = estimateCreditsForProviderFallbacks({ sizeBytes: 0, provider: 'grok', medical: false, language: 'en', exactAudioSeconds: sizeBytes / 384_000 });
    cachedCredits = floorCredits * 1.5;
    let releaseBodies!: () => void;
    const gate = new Promise<void>((resolve) => { releaseBodies = resolve; });
    let bodiesRead = 0;
    const N = 5;
    const requests = Array.from({ length: N }, () => {
      const body = new ReadableStream<Uint8Array>({
        async pull(controller) {
          bodiesRead += 1;
          await gate;
          controller.enqueue(new Uint8Array(sizeBytes).fill(0x5A));
          controller.close();
        },
      }, { highWaterMark: 0 });
      return new Request(`http://localhost/transcribe?account_key=${ACCOUNT}&language=en`, {
        method: 'POST',
        headers: { 'Content-Type': 'audio/webm', 'Content-Length': String(sizeBytes), 'X-STT-Provider': 'grok' },
        body,
        duplex: 'half',
      } as RequestInit);
    });

    const app = buildApp();
    const pending = requests.map((request) => app.fetch(request));
    // Every request but the one holding the floor is answered while that one
    // is still waiting for its body.
    const early = await Promise.all(pending.map((response) => Promise.race([
      response, new Promise<'pending'>((resolve) => setTimeout(() => resolve('pending'), 200)),
    ])));
    const refusedEarly = early.filter((response) => response !== 'pending' && response.status === 402);
    expect(refusedEarly).toHaveLength(N - 1);
    expect(bodiesRead).toBe(1);

    releaseBodies();
    await Promise.all(pending);
    await settle();
    expect(xaiCalls).toBe(0);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });

  test('a short Opus file on the same balance is served', async () => {
    cachedCredits = halfHourCredits;
    const response = await buildApp().fetch(grokRequest(opusOgg({ seconds: 3 })));
    await settle();

    expect(response.status).toBe(200);
    expect(xaiCalls).toBe(1);
    expect(charges).toHaveLength(1);
    expect(store.outstandingMilli(ACCOUNT)).toBe(0);
  });
});
