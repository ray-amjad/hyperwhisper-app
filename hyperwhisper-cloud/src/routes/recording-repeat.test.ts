// Counting repeated charges must change nothing a caller can see. These run the
// real routes, charge code and credit holds against fake providers, a fake
// licence API and an in-memory repeat counter.

import { afterEach, beforeEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { Hono } from 'hono';
import { pcm16Wav } from '../test-support/wav';
import { stubEnv } from '../test-support/env';
import { createMemoryCreditHoldStore } from '../lib/credit-hold-store-memory';
import type { CreditHoldStore } from '../lib/credit-hold-store';

mock.module('../lib/redis', () => ({
  // Full export surface: a partial redis mock is process-wide in bun.
  redis: {},
  isIPBlocked: async () => false,
  getCachedLicense: async () => ({ isValid: true, credits: 1000, cachedAt: 'cached' }),
  cacheLicense: async () => {},
}));

const { transcribeRoute } = await import('./transcribe');
const { postProcessRoute } = await import('./post-process');
const { drainPendingDeductions } = await import('../middleware/credits');
const { drainPendingHoldReleases, setCreditHoldStoreForTests } = await import('../middleware/credit-holds');
const { drainPendingRepeatCounts, setRepeatStoreForTests } = await import('../lib/recording-repeat');

const SECRET = 'test-internal-secret-value';
const ACCOUNT = 'HW-TEST-AAAA-BBBB-CCCC';
const RECORDING = '3f2b8c1e-7a4d-4e6f-9b0a-1c2d3e4f5a6b';
const TRANSCRIPT = 'the spoken words of this recording';
const CLEAN_UP_TEXT = 'um so this is the text to clean up';
const originalFetch = globalThis.fetch;

const app = new Hono();
app.post('/transcribe', transcribeRoute);
app.post('/post-process', postProcessRoute);

interface Send { id?: string; account?: string; seconds?: number; model?: string; text?: string }

function transcribe({ id, account = ACCOUNT, seconds = 60, model = 'nova-3-general' }: Send = {}) {
  const audio = new Uint8Array(pcm16Wav(seconds));
  return app.fetch(new Request(`http://localhost/transcribe?account_key=${account}&language=en`, {
    method: 'POST',
    headers: {
      'Content-Type': 'audio/wav',
      'Content-Length': String(audio.byteLength),
      'X-STT-Provider': 'deepgram',
      'X-STT-Model': model,
      'X-HyperWhisper-Platform': 'macos',
      'X-HyperWhisper-Version': '2.53.0',
      ...(id === undefined ? {} : { 'X-HyperWhisper-Recording-Id': id }),
    },
    body: audio,
  }));
}

function postProcess({ id, account = ACCOUNT, text = CLEAN_UP_TEXT }: Send = {}) {
  const raw = JSON.stringify({ account_key: account, text, prompt: 'Fix the grammar.' });
  return app.fetch(new Request('http://localhost/post-process', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'Content-Length': String(Buffer.byteLength(raw)),
      ...(id === undefined ? {} : { 'X-HyperWhisper-Recording-Id': id }),
    },
    body: raw,
  }));
}

let lines: string[];
let charges: string[];
let holdCalls: unknown[][];
let deepgram: () => Response;
let chargeStatus: number;
let counters: Map<string, number>;
let restore: Array<() => void>;

const countStore = {
  eval: async (_script: string, keys: string[]) => {
    const next = (counters.get(keys[0]) ?? 0) + 1;
    counters.set(keys[0], next);
    return next as never;
  },
};

async function settle(): Promise<void> {
  await drainPendingDeductions(2000);
  await drainPendingHoldReleases(2000);
  await drainPendingRepeatCounts(2000);
}

const logged = (event: string) => lines.flatMap((line) => {
  try {
    const parsed = JSON.parse(line) as Record<string, unknown>;
    return parsed.event === event ? [parsed] : [];
  } catch {
    return [];
  }
});
const counted = () => logged('credits.repeat_counted');

/** The hold store, recording each call without the ids that differ per request. */
function recordingHoldStore(): CreditHoldStore {
  return new Proxy(createMemoryCreditHoldStore(), {
    get(target, name) {
      const value = Reflect.get(target, name) as unknown;
      if (typeof value !== 'function') return value;
      return (...args: unknown[]) => {
        holdCalls.push([String(name), JSON.stringify(args)
          .replace(/[0-9a-f]{8}-[0-9a-f-]{27}/g, '<id>')
          .replace(/\d{13}/g, '<ms>')]);
        return (value as (...a: unknown[]) => unknown).apply(target, args);
      };
    },
  });
}

beforeEach(() => {
  lines = [];
  charges = [];
  holdCalls = [];
  counters = new Map();
  chargeStatus = 200;
  deepgram = () => Response.json({
    metadata: { duration: 60 },
    results: { channels: [{ alternatives: [{ transcript: TRANSCRIPT, confidence: 0.99 }] }] },
  });
  const capture = (...args: unknown[]) => {
    lines.push(args.map((arg) => (typeof arg === 'string' ? arg : Bun.inspect(arg))).join(' '));
  };
  const spies = (['log', 'warn', 'error'] as const).map((level) => spyOn(console, level).mockImplementation(capture));
  restore = [
    stubEnv('HYPERWHISPER_INTERNAL_SECRET', SECRET),
    stubEnv('DEEPGRAM_API_KEY', 'test-deepgram-key'),
    stubEnv('GROQ_API_KEY', 'test-groq-key'),
    stubEnv('CEREBRAS_API_KEY', 'test-cerebras-key'),
    ...spies.map((spy) => () => spy.mockRestore()),
  ];
  setCreditHoldStoreForTests(recordingHoldStore());
  setRepeatStoreForTests(countStore);
  globalThis.fetch = mock(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.includes('/api/license/credits')) {
      charges.push(String(init?.body));
      return Response.json({ credits_remaining: 900 }, { status: chargeStatus });
    }
    // Every upstream takes a moment, as a real one does.
    await Bun.sleep(15);
    if (url.includes('api.deepgram.com')) return deepgram();
    if (url.includes('api.groq.com') && url.includes('/audio/')) {
      return Response.json({ text: TRANSCRIPT, language: 'en', duration: 60 });
    }
    if (url.includes('/chat/completions')) {
      return Response.json({
        choices: [{ message: { content: 'This is the text to clean up.' }, finish_reason: 'stop' }],
        usage: { prompt_tokens: 5000, completion_tokens: 2000, total_tokens: 7000 },
      });
    }
    throw new Error(`Unexpected fetch: ${url}`);
  }) as unknown as typeof fetch;
});

afterEach(async () => {
  await settle();
  setCreditHoldStoreForTests(null);
  setRepeatStoreForTests(null);
  globalThis.fetch = originalFetch;
  for (const undo of restore) undo();
});

/** Everything one send does that a caller, the licence API or the hold store sees. */
async function observe(send: () => Response | Promise<Response>) {
  charges = [];
  holdCalls = [];
  const response = await send();
  const requestId = response.headers.get('X-Request-ID') ?? 'none';
  const body = (await response.text()).replaceAll(requestId, '<request>');
  const headers = [...response.headers].map(([name, value]) => [name, value.replaceAll(requestId, '<request>')]);
  await settle();
  return { status: response.status, headers, body, charges, holdCalls };
}

for (const [name, send] of [['/transcribe', transcribe], ['/post-process', postProcess]] as const) {
  describe(`${name}: the header changes nothing`, () => {
    test('status, headers, body, charge and holds are the same, first send and repeat', async () => {
      const without = await observe(() => send());
      expect(without.status).toBe(200);
      expect(without.charges).toHaveLength(1);
      expect(without.holdCalls.length).toBeGreaterThan(0);
      expect(counted()).toHaveLength(0);
      expect(await observe(() => send({ id: RECORDING }))).toEqual(without);
      expect(await observe(() => send({ id: RECORDING }))).toEqual(without);
      expect(counted().map((e) => e.repeatNumber)).toEqual([0, 1]);
    });

    test('a bad ID is served and charged as usual, and not counted', async () => {
      const without = await observe(() => send());
      for (const id of [
        '',
        'not-a-uuid',
        RECORDING.toUpperCase(),
        '3f2b8c1e-7a4d-1e6f-9b0a-1c2d3e4f5a6b', // version 1
        `${RECORDING}, ${RECORDING}`,
        'x'.repeat(5000),
      ]) {
        expect(await observe(() => send({ id }))).toEqual(without);
      }
      expect(counters.size).toBe(0);
    });

    test('no internal secret: the same reply, not counted', async () => {
      const without = await observe(() => send());
      restore.push(stubEnv('HYPERWHISPER_INTERNAL_SECRET', undefined));
      expect(await observe(() => send({ id: RECORDING }))).toEqual(without);
      restore.pop()!();
      expect(counters.size).toBe(0);
    });

    test('the counter down: the same reply', async () => {
      const without = await observe(() => send());
      setRepeatStoreForTests({ eval: async () => { throw new Error('connection refused'); } });
      expect(await observe(() => send({ id: RECORDING }))).toEqual(without);
      expect(logged('credits.repeat_not_counted')).toHaveLength(1);
    });

    test('the counter stalled: the reply does not wait for it', async () => {
      let release: () => void = () => {};
      setRepeatStoreForTests({
        eval: () => new Promise((resolve) => { release = () => resolve(1 as never); }),
      });
      const response = await send({ id: RECORDING });
      expect(response.status).toBe(200);
      await response.text();
      await drainPendingDeductions(2000);
      expect(charges).toHaveLength(1);
      expect(counted()).toHaveLength(0);
      await Bun.sleep(5);
      release();
      await settle();
      expect(counted()).toHaveLength(1);
    });

    test('a charge the licence API refused is not counted', async () => {
      chargeStatus = 500;
      expect((await send({ id: RECORDING })).status).toBe(200);
      await settle();
      expect(logged('credits.deduction_failed')).toHaveLength(1);
      expect(counters.size).toBe(0);
    });

    test('nothing secret is logged or used as the stored key', async () => {
      await send({ id: RECORDING });
      await send({ id: RECORDING });
      await settle();
      const [key] = [...counters.keys()];
      expect(counters.size).toBe(1);
      expect(key).toMatch(/^recording_repeat:[0-9a-f]{64}$/);
      const output = lines.join('\n');
      for (const secret of [RECORDING, ACCOUNT, SECRET, key.split(':')[1], TRANSCRIPT, CLEAN_UP_TEXT]) {
        expect(output).not.toContain(secret);
      }
    });
  });
}

describe('what counts as the same work', () => {
  test('changed audio, account, model or recording each start at 0', async () => {
    const sends: Send[] = [
      {},
      { seconds: 61 },
      { account: 'HW-TEST-AAAA-BBBB-DDDD' },
      { model: 'nova-3-medical' },
      { id: '3f2b8c1e-7a4d-4e6f-9b0a-1c2d3e4f5a6c' },
    ];
    for (const change of sends) expect((await transcribe({ id: RECORDING, ...change })).status).toBe(200);
    await settle();
    expect(counted().map((e) => e.repeatNumber)).toEqual([0, 0, 0, 0, 0]);
    expect(counters.size).toBe(5);
  });

  test('the transcription and its clean-up share the ID and count apart; other text counts apart too', async () => {
    await transcribe({ id: RECORDING });
    await postProcess({ id: RECORDING });
    await postProcess({ id: RECORDING, text: 'other text' });
    await settle();
    expect(counted().map((e) => [e.operation, e.repeatNumber])).toEqual([
      ['transcribe', 0], ['post_process', 0], ['post_process', 0],
    ]);
  });

  test('a repeat answered by a fallback is still the same work', async () => {
    await transcribe({ id: RECORDING });
    await settle();
    deepgram = () => new Response('busy', { status: 429 });
    expect((await transcribe({ id: RECORDING })).status).toBe(200);
    await settle();
    const [first, repeat] = counted();
    expect(first).toMatchObject({ repeatNumber: 0, requestedProvider: 'deepgram', answeringProvider: 'deepgram' });
    expect(repeat).toMatchObject({
      operation: 'transcribe',
      repeatNumber: 1,
      wouldBeFree: true,
      requestedProvider: 'deepgram',
      requestedModel: 'nova-3-general',
      answeringProvider: 'groq',
      clientPlatform: 'macos',
      clientVersion: '2.53.0',
    });
    expect(repeat.creditsCharged).toBe(JSON.parse(charges[1]).amount);
    expect(repeat.costUsd as number).toBeGreaterThan(0);
  });

  test('a request nothing was charged for is not counted', async () => {
    deepgram = () => Response.json({ metadata: { duration: 60 }, results: { channels: [{ alternatives: [{ transcript: '' }] }] } });
    globalThis.fetch = ((inner) => (async (input: RequestInfo | URL, init?: RequestInit) => (
      String(input).includes('api.groq.com')
        ? Response.json({ text: '', language: 'en', duration: 60 })
        : inner(input, init)
    )) as unknown as typeof fetch)(globalThis.fetch);
    expect((await transcribe({ id: RECORDING })).status).toBe(200);
    await settle();
    expect(charges).toHaveLength(0);
    expect(counters.size).toBe(0);
  });
});
